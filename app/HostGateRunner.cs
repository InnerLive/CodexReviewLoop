using System.ComponentModel;
using System.Diagnostics;
using System.Text.Json.Nodes;

namespace ReviewLoop;

internal static class GateRunner
{
    internal static string Resolve(Repository repo, string executable)
    {
        var path = Environment.ExpandEnvironmentVariables(executable);
        if (!Path.IsPathRooted(path) && !path.Contains('/') && !path.Contains('\\'))
        {
            string[] extensions = OperatingSystem.IsWindows() && !Path.HasExtension(path)
                ? [".exe", ".com", ".cmd", ".bat", ".ps1", ""] : [""];
            path = extensions.Select(ext => CodexClient.Find(path + ext)).FirstOrDefault(candidate => candidate != null)
                ?? throw new FileNotFoundException("Executable not found: " + executable);
        }
        path = Path.GetFullPath(path, repo.Root);
        if (!File.Exists(path)) throw new FileNotFoundException("Executable not found: " + path);
        return path;
    }

    internal static void Preflight(Repository repo, IEnumerable<HostGate> gates)
    {
        foreach (var gate in gates)
        {
            try { Prepare(repo, gate.FilePath, gate.Arguments); }
            catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
            {
                throw new InvalidOperationException($"Host gate '{gate.Name}' cannot start. Check executable '{gate.FilePath}'.", e);
            }
        }
    }

    static ProcessStartInfo Prepare(Repository repo, string executable, string[] arguments)
    {
        var path = Resolve(repo, executable);
        if (!OperatingSystem.IsWindows() && !path.EndsWith(".ps1", StringComparison.OrdinalIgnoreCase) &&
            (File.GetUnixFileMode(path) & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0)
            throw new UnauthorizedAccessException("Missing execute permission: " + path);
        return CodexClient.Launcher(path, arguments, repo.Root, clearHelpers: false);
    }

    internal static int Run(Repository repo, JsonObject recovery, Action save, string directory,
        string executable, string[] arguments, string mode, string[] patterns, long inactivitySeconds,
        CancellationToken token, Action<string>? log = null, string name = "Host gate",
        Action<ProcessResult, string>? observe = null)
    {
        if (recovery.Count != 0) Recover(repo, recovery, save, executable, arguments, mode, patterns, name);
        token.ThrowIfCancellationRequested();
        ProcessStartInfo info;
        try { info = Prepare(repo, executable, arguments); }
        catch (Exception e) when (e is IOException or ArgumentException or InvalidOperationException or UnauthorizedAccessException)
        {
            log?.Invoke(Safe.Text($"{name} could not start: {e.Message}"));
            return -1;
        }
        repo.RequireCleanIndex();
        var backup = repo.Backup(directory);
        var stdout = Path.Combine(directory, $"gate-{Guid.NewGuid():N}.txt");
        recovery["Name"] = name;
        recovery["Executable"] = executable;
        recovery["Arguments"] = Checkpoint.Node(arguments);
        recovery["Backup"] = backup;
        recovery["LogPath"] = stdout;
        save();
        log?.Invoke($"{name} · {stdout}");
        ProcessResult result;
        try
        {
            result = ProcessRunner.Run(info, stdout, stdout + ".stderr.txt", inactivitySeconds, token,
                status: log, displayName: name);
        }
        catch (Win32Exception e)
        {
            log?.Invoke(Safe.Text($"{name} could not start: {e.Message}"));
            return -1;
        }
        finally
        {
            Recover(repo, recovery, save, executable, arguments, mode, patterns, name);
        }
        observe?.Invoke(result, stdout);
        log?.Invoke($"{name} · exit {result.ExitCode} · {result.Duration.TotalSeconds:F1}s");
        if (result.ExitCode != 0)
            foreach (var line in (result.Stdout + "\n" + result.Stderr).Split('\n', StringSplitOptions.RemoveEmptyEntries).TakeLast(8))
                log?.Invoke(Checkpoint.Plain(line));
        return result.ExitCode;
    }

    // Only the policy may change on resume. Persist what the command left
    // before assessing permission so subsequent edits cannot become disposable.
    internal static void Recover(Repository repo, JsonObject recovery, Action save, string executable,
        string[] arguments, string mode, string[] patterns, string name = "Host gate")
    {
        if (recovery.Count == 0) return;
        if (recovery.Text("Name") != name || recovery.Text("Executable") != executable ||
            !recovery.Strings("Arguments").SequenceEqual(arguments))
            throw new InvalidOperationException("The saved gate command has changed. Restore it before recovery.");
        var backup = recovery.Object("Backup");
        repo.ValidateBackup(backup);
        var baseline = backup.Object("Snapshot");
        if (recovery["Observed"] == null)
        {
            recovery["Observed"] = repo.Snapshot();
            save();
        }
        var observed = recovery.Object("Observed");
        var paths = Repository.GateMutations(baseline, observed);
        var policy = new ChangePolicy(mode, patterns);
        if (!paths.All(policy.Allows))
            throw new InvalidOperationException($"{name} changed repository paths: {string.Join(", ", paths)}. " +
                "Changes preserved. Review the saved command and files before opting into RestoreAll for disposable changes.");
        if (paths.Length > 0) repo.RestoreGate(backup, observed);
        else repo.AssertUnchanged(baseline);
        recovery.Clear();
        save();
    }
}
