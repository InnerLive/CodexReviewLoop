using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop.Tests;

internal sealed class Fixture : IDisposable
{
    internal static readonly string Exe = Environment.GetEnvironmentVariable("REVIEWLOOP_TEST_PACKAGE") ??
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "reviewloop.exe" : "reviewloop");
    internal static readonly string Fake = Environment.GetEnvironmentVariable("REVIEWLOOP_TEST_FAKE") ??
        Path.Combine(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "FakeCodex.exe" : "FakeCodex");
    static readonly string GitPath = CodexClient.Find(OperatingSystem.IsWindows() ? "git.exe" : "git")!;
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reviewloop-");
    internal readonly string Home;
    internal string FileAt(string name) => Path.Join(root.FullName, name);
    internal string Repo => FileAt("résumé repo");
    internal string Profile => FileAt("config.toml");
    internal string Head { get; }
    internal string Gate => FileAt("gates.log");
    internal string Test => FileAt("tests.log");
    internal string Signal => FileAt("continue");
    internal string Log => FileAt("calls.jsonl");
    internal string Plan => FileAt("plan.json");
    internal JsonObject[] Calls => File.ReadAllLines(Log).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();
    internal static object Clean => new { result = "No findings." };
    internal static object Finding => new { result = "- [P1] fixture-defect in README.txt:1" };
    internal static object Advice => new { result = """{"schemaVersion":"3.0","summary":"Repair export","approach":"fixture-approach","steps":[],"considerations":[],"orders":[{"id":"W-1","objective":"Preserve export","rationale":"Consumer contract","doneWhen":"Both files agree","evidence":["README.txt"]}],"selectedWorkIds":["W-1"]}""" };
    internal static object Accept => new { result = """{"schemaVersion":"2.0","accept":true,"summary":"Accepted","feedback":[],"commitMessage":{"subject":"Repair export","rationale":"Restore consumer contract","changes":["Align both files"]},"newOrders":[],"workOutcomes":[{"id":"W-1","status":"accepted","evidence":"Export matches"}],"goalComplete":true}""" };
    internal static object Reject => new { result = """{"schemaVersion":"2.0","accept":false,"summary":"Recheck","feedback":["Recheck export"],"commitMessage":{"subject":"","rationale":"","changes":[]},"newOrders":[],"workOutcomes":[],"goalComplete":false}""" };
    internal object Repair(bool wait = false, string text = "fixed", bool mutate = true) => new
    {
        result = JsonSerializer.Serialize(new
        {
            schemaVersion = "3.0",
            summary = "fixture-fix",
            targetedTest = new
            {
                available = true,
                executable = Fake,
                arguments = wait ? new[] { "gate", Test, Signal } : ["gate", Test]
            }
        }),
        mutations = mutate ? new[] { new { path = "README.txt", content = text }, new { path = "added.txt", content = "retained" } } : []
    };
    internal void Queue(params object[] entries) => Write(Plan, Node(entries));
    internal void Drained() => Assert.Empty(Runs.Read(Plan).AsArray());

    internal Fixture(string? home = null, bool agents = false)
    {
        Home = home ?? FileAt("home");
        Directory.CreateDirectory(Repo);
        Git("init", "-q", "-b", "main");
        Git("config", "user.email", "fixture@example.invalid");
        Git("config", "user.name", "Parity Tests");
        Git("config", "core.autocrlf", "false");
        File.WriteAllText(Path.Join(Repo, "README.txt"), "before");
        if (agents) File.WriteAllText(Path.Join(Repo, "AGENTS.md"), "Original guidance");
        Git("add", ".");
        Git("commit", "-qm", "initial");
        Head = Git("rev-parse", "HEAD");
        Git("switch", "-qc", "feature");
        Configure();
    }

    internal void Configure(int passes = 1, int max = 4, int attempts = 1, int critic = 0, int lessons = 0, bool after = false,
        bool auto = true, bool wait = false, string? gate = null)
    {
        var args = wait ? new[] { "gate", Gate, Signal } : ["gate", Gate];
        File.WriteAllText(Profile, $$"""
            Name='Supervision'
            RepositoryPath={{JsonSerializer.Serialize(Repo)}}
            LogRoot='logs'
            ReviewBase='main'
            ReviewerInstructions='fixture-guidance'
            CleanPassesRequired={{passes}}
            MaxReviewCycles={{max}}
            MaxFixAttempts={{attempts}}
            CriticStartAfterReviews={{critic}}
            LessonsLearnedCommitThreshold={{lessons}}
            ReviewAfterLessonsLearnedCommit={{JsonSerializer.Serialize(after)}}
            AutoCommit={{JsonSerializer.Serialize(auto)}}
            CommitMessagePrefix='Fix'
            HostGates=[{Name='Fixture gate',FilePath={{JsonSerializer.Serialize(gate ?? Fake)}},Arguments={{JsonSerializer.Serialize(args)}}}]
            """);
    }

    internal static void EnvironmentFor(ProcessStartInfo info, string home)
    {
        var env = info.Environment;
        foreach (var key in env.Keys.ToArray())
            if (key.StartsWith("GIT_") || key.StartsWith("CODEX_") || key.StartsWith("REVIEWLOOP_") || key.StartsWith("OPENAI_"))
                env.Remove(key);
        env["PATH"] = string.Join(Path.PathSeparator, Path.GetDirectoryName(GitPath), OperatingSystem.IsWindows() ? Environment.SystemDirectory : "/bin");
        env["REVIEWLOOP_HOME"] = home;
        var dir = Path.GetDirectoryName(home)!;
        env["CODEX_HOME"] = Path.Join(dir, "codex");
        env["GIT_CONFIG_NOSYSTEM"] = "1";
        env["GIT_CONFIG_GLOBAL"] = Path.Join(dir, "empty.gitconfig");
        env["CODEX_REVIEW_LOOP_FAKE_LOG"] = Path.Join(dir, "calls.jsonl");
        env["CODEX_REVIEW_LOOP_FAKE_INVOCATION_SEQUENCE"] = Path.Join(dir, "plan.json");
    }

    internal Dictionary<string, string> Variables { get; } = new();
    internal async Task<string> Start(string exe, int expected, params string[] args)
    {
        var info = new ProcessStartInfo(exe) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        EnvironmentFor(info, Home);
        info.Environment["CODEX_REVIEW_LOOP_FAKE_LOG"] = Log;
        info.Environment["CODEX_REVIEW_LOOP_FAKE_INVOCATION_SEQUENCE"] = Plan;
        foreach (var (key, value) in Variables) info.Environment[key] = value;
        foreach (var arg in args) info.ArgumentList.Add(arg);
        using var process = Process.Start(info)!;
        var output = process.StandardOutput.ReadToEndAsync();
        var error = process.StandardError.ReadToEndAsync();
        try
        {
            using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(4));
            await process.WaitForExitAsync(timeout.Token);
            var (stdout, stderr) = ((await output).TrimEnd(), await error);
            Assert.True(process.ExitCode == expected, $"{args.FirstOrDefault()} exit {process.ExitCode}, expected {expected}. {stderr}\n{stdout}");
            return stdout;
        }
        finally
        {
            if (!process.HasExited) { process.Kill(true); process.WaitForExit(); }
        }
    }

    internal string Git(params string[] args) => Start(GitPath, 0, ["-C", Repo, .. args]).GetAwaiter().GetResult();
    internal Task<string> Cli(int expected, params string[] args) => Start(Exe, expected, args);
    internal string[] Options => ["run", "--repo", Repo, "--config", Profile, "--codex-path", Fake, "--heartbeat-seconds", "0"];
    internal async Task<JsonObject> Run(int code = 0, params string[] args)
    {
        var response = JsonNode.Parse(await Cli(code, [.. Options, "--json", .. args]))!.AsObject();
        Assert.Equal(code, response.Number("ExitCode"));
        return response;
    }

    internal static async Task Wait(string path, Task<string> running)
    {
        using var timer = new CancellationTokenSource(TimeSpan.FromSeconds(110));
        while (!File.Exists(path))
        {
            if (running.IsCompleted) throw new Exception("Worker exited prematurely: " + await running);
            await Task.Delay(100, timer.Token);
        }
    }
    public void Dispose() => DeleteTemporaryRoot(root);

    internal static void DeleteTemporaryRoot(DirectoryInfo root)
    {
        root.Refresh();
        if (!root.Exists || root.LinkTarget != null || !root.Name.StartsWith("reviewloop-", StringComparison.Ordinal) ||
            root.Parent!.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException("Unexpected test root.");
        // Git objects can be read-only. Never visit linked files or directories
        // while clearing attributes, even in a repository created by a test.
        if (OperatingSystem.IsWindows())
            foreach (var file in root.EnumerateFiles("*", new EnumerationOptions
            {
                RecurseSubdirectories = true,
                AttributesToSkip = FileAttributes.ReparsePoint,
                IgnoreInaccessible = false
            }))
                if (file.IsReadOnly) file.IsReadOnly = false;
        root.Delete(true);
    }
}
