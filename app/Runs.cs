using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReviewLoop;

// Registration is only a discovery hint. All decisions use the checkpoint
// under the repository lease. The browser never supplies a filesystem path.
internal record Registration(string Path, string[] Arguments, int Pid, long Started, string? BootId = null);
internal record Run(string Id, string Root, string Repo, string Branch, string Status, string Stage,
    int Cycle, int Clean, string? PauseId, bool ProcessAlive, string Updated);

internal static class Runs
{
    internal static string Home => Path.GetFullPath(Environment.GetEnvironmentVariable("REVIEWLOOP_HOME")
        ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "ReviewLoop"));
    internal static string Index => Path.Combine(Home, "index");
    internal static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    internal static string Id(string path) => Checkpoint.Hash(Canonical(path))[..24];

    // A mailbox or registration can be reached through a junction in any
    // ancestor, even when the final directory has not yet been created.
    internal static string Canonical(string path)
    {
        var full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(path));
        var hops = 0;
        var ancestor = new DirectoryInfo(full);
        while (ancestor != null)
        {
            if (ancestor.Exists && (ancestor.Attributes & FileAttributes.ReparsePoint) != 0 &&
                ancestor.ResolveLinkTarget(true) is { } target)
            {
                if (++hops > 40) throw new InvalidDataException("Too many directory links.");
                full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(
                    Path.GetRelativePath(ancestor.FullName, full), target.FullName));
                ancestor = new DirectoryInfo(full);
            }
            else ancestor = ancestor.Parent;
        }
        return OperatingSystem.IsWindows() ? full.ToUpperInvariant() : full;
    }

    internal static void RequireExternal(string path, string repo)
    {
        var directory = Canonical(path);
        var root = Canonical(repo);
        var prefix = Path.EndsInDirectorySeparator(root) ? root : root + Path.DirectorySeparatorChar;
        if (directory == root || directory.StartsWith(prefix, StringComparison.Ordinal))
            throw new InvalidDataException("ReviewLoop storage and the operator mailbox must be outside the reviewed worktree.");
    }

    internal static bool Same(string a, string b) => Path.GetFullPath(a).Equals(Path.GetFullPath(b),
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);

    internal static JsonNode Read(string path)
    {
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        return JsonNode.Parse(stream, documentOptions: new() { MaxDepth = 100, AllowDuplicateProperties = false })
            ?? throw new InvalidDataException("Expected a JSON document.");
    }

    internal static Registration Load(string id)
    {
        if (id.Length != 24 || !id.All(char.IsAsciiHexDigit)) throw new ArgumentException("Invalid run ID.");
        var entry = Read(Path.Combine(Index, id + ".json")).Deserialize<Registration>()!;
        if (entry == null || string.IsNullOrEmpty(entry.Path) || !Path.IsPathFullyQualified(entry.Path)
            || Path.GetFileName(entry.Path) != "run-v1.json" || Id(entry.Path) != id || entry.Arguments == null)
            throw new InvalidDataException("Mismatched registration.");
        return entry;
    }

    internal static (long Started, string? BootId) Identity(Process process)
    {
        if (!OperatingSystem.IsLinux()) return (process.StartTime.ToUniversalTime().Ticks, null);
        // Linux reports start ticks since boot. Converting them to wall time in
        // two different processes can disagree after a clock adjustment.
        var stat = File.ReadAllText($"/proc/{process.Id}/stat");
        // The second field (comm) may itself contain spaces and parentheses.
        var fields = stat[(stat.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries);
        if (fields.Length < 20 || !long.TryParse(fields[19], out var ticks))
            throw new InvalidDataException("Missing Linux process start time.");
        return (ticks, File.ReadAllText("/proc/sys/kernel/random/boot_id").Trim());
    }

    internal static Run Get(string id) => Get(id, out _);

    internal static Run Get(string id, out JsonObject checkpoint)
    {
        var entry = Load(id);
        var state = Read(entry.Path).AsObject();
        checkpoint = state;
        var root = Path.GetDirectoryName(entry.Path)!;
        if (state["Format"]?.ToString() != "reviewloop-dotnet-1" ||
            state["RunRoot"]?.ToString() is not { Length: > 0 } savedRoot ||
            Canonical(root) != Canonical(savedRoot) || Path.GetFileName(savedRoot) != state["RunId"]?.ToString())
            throw new InvalidDataException("Mismatched run identity.");
        root = savedRoot;
        bool live = false;
        try
        {
            using var process = Process.GetProcessById(entry.Pid);
            live = !process.HasExited && Identity(process) == (entry.Started, entry.BootId);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or
            System.ComponentModel.Win32Exception or FileNotFoundException or DirectoryNotFoundException)
        { }
        string Field(string key) => state[key]?.GetValue<string>() is { Length: > 0 } value ? value :
            throw new InvalidDataException($"Missing run field {key}.");
        int Count(string key) => state[key]?.GetValue<int>() ?? throw new InvalidDataException($"Missing run field {key}.");
        var status = Field("Status");
        return new(id, root, Field("RepoPath"), Field("Branch"),
            status, Field("Stage"), Count("ReviewCycle"), Count("CleanPasses"),
            status == "paused" ? state["Operator"]?["Pause"]?["UserPauseId"]?.ToString() : null,
            live, Field("UpdatedAt"));
    }

    internal static IEnumerable<Run> List()
    {
        if (!Directory.Exists(Index)) yield break;
        foreach (var file in Directory.EnumerateFiles(Index, "*.json"))
        {
            Run run;
            try { run = Get(Path.GetFileNameWithoutExtension(file)); }
            catch (Exception e) when (e is IOException or JsonException or InvalidDataException or ArgumentException
                or InvalidOperationException or UnauthorizedAccessException or FormatException)
            {
                Console.Error.WriteLine($"Unavailable run: {Path.GetFileNameWithoutExtension(file)}");
                continue;
            }
            if (run.Status is "running" or "paused" or "limit_reached" || run.ProcessAlive) yield return run;
        }
    }

    internal static string[] Resume(string id, string? pause)
    {
        var current = Get(id);
        if (current.ProcessAlive || current.Status is not ("paused" or "limit_reached"))
            throw new InvalidOperationException("The selected process has not exited at a safe halt.") { Data = { ["code"] = "unsafeResume" } };
        if (!string.Equals(current.PauseId ?? "", pause ?? "", StringComparison.Ordinal))
            throw new InvalidOperationException("The release does not match the current pause.") { Data = { ["code"] = "stalePause" } };
        return Load(id).Arguments;
    }
}

public sealed class RunSession : IDisposable
{
    internal string[] Arguments { get; set; } = [];
    internal string? ExpectedId { get; init; }
    internal string? Release { get; init; }
    internal bool Monitor { get; init; }
    internal Action<string>? Report { get; set; }
    string? registered;
    readonly HashSet<string> reported = [];
    readonly CancellationTokenSource stop = new();
    Task? watch;

    // Called after run selection, inside the original repository lock.
    public void CheckResume(string path, string repo, string branch)
    {
        Runs.RequireExternal(Runs.Home, repo);
        Runs.RequireExternal(Runs.Index, repo);
        foreach (var run in Runs.List())
            if (!string.IsNullOrEmpty(run.PauseId) && Runs.Canonical(run.Repo) == Runs.Canonical(repo) && run.Branch == branch
                && (string.IsNullOrEmpty(path) || Runs.Id(path) != run.Id))
                throw new InvalidOperationException($"Run {run.Id} is on user pause. Release it explicitly first.");
        if (ExpectedId != null && (string.IsNullOrEmpty(path) || Runs.Id(path) != ExpectedId))
            throw new InvalidOperationException("Selected run changed. Refresh the run list.");
        if (string.IsNullOrEmpty(path)) return;
        var state = Runs.Read(path);
        string? actual = state["Status"]?.ToString() == "paused" ? state["Operator"]?["Pause"]?["UserPauseId"]?.ToString() : null;
        if (state["Status"]?.ToString() == "paused")
        {
            var ids = state["Operator"]!["Pause"]!["RequestIds"]!.AsArray().Select(i => i!.ToString()).ToHashSet();
            var reached = state["Operator"]!["Requests"]!.AsArray().Where(r => ids.Contains(r!["Id"]!.ToString())).ToArray();
            if (ids.Count == 0 || reached.Length != ids.Count ||
                reached.Any(r => r!["Status"]?.ToString() != "reached" || r["Kind"]?.ToString() != "pause" ||
                    r["Sender"]?.ToString() is not ("cli" or "dashboard" or "agent") ||
                    (bool?)r["UserPause"] != (r["Sender"]?.ToString() != "agent")) ||
                reached.Any(r => (bool?)r!["UserPause"] == true) != Guid.TryParseExact(actual, "D", out _))
                throw new InvalidDataException("Inconsistent pause ownership in checkpoint.");
        }
        if ((actual ?? "") != (Release ?? ""))
            throw new InvalidOperationException("User pause requires explicit release of the current pause ID.");
    }

    public void Register(string path)
    {
        using var process = Process.GetCurrentProcess();
        var (started, bootId) = Runs.Identity(process);
        var entry = new Registration(path, Arguments, process.Id, started, bootId);
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Runs.Index);
        else Directory.CreateDirectory(Runs.Index, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var target = Path.Combine(Runs.Index, Runs.Id(path) + ".json");
        var tmp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(tmp, JsonSerializer.Serialize(entry));
            File.Move(tmp, target, true);
        }
        finally { File.Delete(tmp); }
        registered = path;
        if (Monitor)
        {
            Report?.Invoke($"Run: {Runs.Id(path)}");
            watch ??= Task.Run(() => MonitorRequests(path, stop.Token));
        }
    }

    // Publishing does not interrupt a long-running role. Report it separately
    // from the authoritative delivery records in Observe, without importing it.
    async Task MonitorRequests(string path, CancellationToken token)
    {
        try
        {
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(3));
            var seen = new HashSet<string>();
            while (await timer.WaitForNextTickAsync(token))
            {
                try
                {
                    var status = Operator.ReadStatus(Runs.Get(Runs.Id(path)));
                    foreach (var request in status["Requests"]!.AsArray())
                    {
                        if (request!["Source"]?.ToString() == "mailbox" && seen.Add(request["Id"]!.ToString()))
                            Report?.Invoke($"Operator: {request["Id"]} {request["Sender"]} {request["Kind"]} {request["Status"]} {Operator.Summary(request["Message"]?.ToString() ?? "")}");
                    }
                }
                catch (Exception ex) when (ex is IOException or InvalidOperationException or JsonException) { }
            }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception) { Console.Error.WriteLine("Live request observation unavailable. Check reviewloop status."); }
    }

    public void Dispose()
    {
        stop.Cancel();
        watch?.GetAwaiter().GetResult();
        stop.Dispose();
    }

    public void Observe(string path)
    {
        // JSON suppresses host output, but status --since still needs the
        // durable delivery outcome after the request leaves the pending list.
        if (registered != path || Report == null) return;
        var requests = Runs.Read(path)["Operator"]?["Requests"]?.AsArray();
        if (requests is null) return;
        foreach (var r in requests)
        {
            var summary = $"{r!["Id"]} {r["Sender"]} {r["Kind"]} {r["Status"]?.ToString() ?? r["Deliveries"]?.ToJsonString()}";
            if (reported.Add(summary)) Report($"Operator: {summary} {Operator.Summary(r["Message"]?.ToString() ?? "")}");
        }
    }
}
