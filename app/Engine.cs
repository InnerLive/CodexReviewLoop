using System.Collections;
using System.Text.Json;
using System.Text.Json.Nodes;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal sealed partial class Engine(RunSession session, Hashtable parameters)
{
    readonly CancellationTokenSource stop = new();
    Configuration config = null!;
    ModelSettings settings = null!;
    Repository repo = null!;
    Operator op = null!;
    JsonObject state = null!;
    string path = "", ledger = "", executable = "", output = "";
    int heartbeat;
    string Root => state.Text("RunRoot");
    string Stage { get => state.Text("Stage"); set => state["Stage"] = value; }
    string Head => state.Text("CurrentHead");
    int Cycle => state.Number("ReviewCycle");
    string? Arg(string name) => (string?)parameters[name];
    bool Has(string name) => parameters.ContainsKey(name);
    ConsoleRenderer? terminal;
    void Report(string message) => (terminal ??= new ConsoleRenderer(Root, !Has("Json"), Arg("ColorMode") ?? "Auto")).Write(message);
    string BackupPath => Path.Combine(Root, "recovery", Guid.NewGuid().ToString("N"));

    void Save()
    {
        state["UpdatedAt"] = Stamp;
        FindingLedger.Validate(Ledger);
        Ledger["Revision"] = Ledger.Number("Revision") + 1;
        Ledger["UpdatedAt"] = Stamp;
        Write(path, state);
        Write(ledger, state.Object("Ledger"));
        session.Observe(path);
    }

    JsonObject Result(string status, int exitCode, string reason)
    {
        Report($"{status} · {reason}");
        string[] steps = exitCode switch
        {
            0 => [],
            2 when state.Array("RoleCalls").LastOrDefault().Text("FailureKind") == "cyber_safeguard" =>
                ["Review the provider notice and retain the failed checkpoint. Wait for authorization before any explicit retry."],
            4 => [$"reviewloop resume {Runs.Id(path)}"],
            _ => [$"reviewloop status {Runs.Id(path)}"]
        };
        foreach (var step in steps) Report(step);
        return Node(new
        {
            Status = status,
            ExitCode = exitCode,
            Reason = Plain(reason),
            RunRoot = Root,
            StatePath = path,
            LedgerPath = ledger,
            ReviewCycles = Cycle,
            CleanPasses = state.Number("CleanPasses"),
            NextSteps = steps
        }).AsObject();
    }

    internal JsonObject Run()
    {
        repo = new Repository(Arg("RepoPath")!);
        config = Configuration.Load(Arg("ConfigPath")!, repo.Root);
        output = (Arg("OutputMode") ?? "compact").ToLowerInvariant();
        if (output is not ("compact" or "balanced" or "detailed") ||
            !int.TryParse(Arg("HeartbeatSeconds") ?? "30", out heartbeat) || heartbeat < 0 ||
            (Arg("ColorMode") ?? "Auto").ToLowerInvariant() is not ("auto" or "never" or "ansi" or "always" or "host"))
            throw new ArgumentException("Invalid output mode, color mode or heartbeat interval.");
        using var lease = repo.Acquire(Has("RequalificationDryRun"));
        void Cancel(object? sender, ConsoleCancelEventArgs e)
        {
            e.Cancel = true;
            terminal?.Interrupt();
            stop.Cancel();
        }
        session.Report = Report;
        Console.CancelKeyPress += Cancel;
        try { return Start(); }
        finally { Console.CancelKeyPress -= Cancel; terminal?.Dispose(); stop.Dispose(); }
    }

    JsonObject Start()
    {
        Runs.RequireExternal(config.LogRoot, repo.Root);
        // An interrupted analysis may have switched branches or detached HEAD.
        // The recovery pointer lives outside the repository and is tied to this worktree.
        string? interrupted = null;
        if (File.Exists(RecoveryPointer))
        {
            var pointer = Runs.Read(RecoveryPointer);
            var file = pointer.Text("Path");
            var candidate = Runs.Read(file);
            if (!Runs.Same(candidate.Text("RepoPath"), repo.Root)) throw new InvalidDataException("Foreign recovery pointer.");
            if (candidate["ActiveRoleCall"] is { } active && active.Text("CallId") == pointer.Text("CallId") &&
                active.Text("Role") is "Reviewer" or "Critic")
            {
                if (Has("NewRun")) throw new InvalidOperationException("Resume interrupted analysis before starting another run.");
                interrupted = file;
            }
        }
        var branch = interrupted == null ? repo.Branch : Runs.Read(interrupted).Text("Branch");
        if (branch.Length == 0) throw new InvalidOperationException("Check out a branch before starting a review.");
        var key = OperatingSystem.IsWindows() ? repo.Root.ToUpperInvariant() : repo.Root;
        var parent = Path.Combine(config.LogRoot, Hash(key + "\n" + branch)[..20]);
        ledger = Path.Combine(parent, "ledger-v2.json");
        var latest = Directory.Exists(parent) ? Directory.EnumerateDirectories(parent)
            .Select(d => Path.Combine(d, "run-v1.json")).Where(File.Exists).OrderDescending(StringComparer.Ordinal).FirstOrDefault() : null;
        if (latest != null && !Has("NewRun"))
        {
            state = Runs.Read(latest).AsObject();
            if (state.Text("Status") != "completed" || state.Text("CurrentHead") == repo.Head) path = latest;
        }
        if (interrupted != null && (path == "" || !Runs.Same(interrupted, path)))
        {
            if (path == "" || state.Text("Status") != "completed" || branch != repo.Branch ||
                !Runs.Same(Path.GetDirectoryName(Path.GetDirectoryName(interrupted)!)!, parent) ||
                ReadStamp(state.Text("CreatedAt")) <= ReadStamp(Runs.Read(interrupted).Text("CreatedAt")))
                throw new InvalidDataException("Resume the interrupted analysis with its original profile.");
            interrupted = null;
        }
        session.CheckResume(path, repo.Root, branch);
        var fresh = path.Length == 0;
        var setting = Arg("ReviewBase") ?? (fresh ? config.ReviewBase : state.Text("ReviewBaseSetting"));
        var reviewBase = setting.Equals("Auto", StringComparison.OrdinalIgnoreCase)
            ? fresh ? repo.AutomaticBase : state.Text("ReviewBase") : setting;
        var commit = interrupted != null ? state.Text("ReviewBaseCommit") : repo.Resolve(reviewBase);
        var speed = (Arg("Speed") ?? (fresh ? "standard" : state.Text("Speed"))).ToLowerInvariant();
        if (speed is not ("standard" or "fast")) throw new ArgumentException("Expected standard or fast speed.");
        var task = Arg("TaskContext") ?? (fresh ? "" : state.Text("TaskContext"));
        string Fingerprint(string context) => config.Fingerprint(setting, Arg("ReviewerInstructions"), context);
        var fingerprint = Fingerprint(task);
        string Bind(string value) => Hash(value + "\n" + state.Text("RunId"));
        if (!fresh)
        {
            if (state.Text("Format") != "reviewloop-dotnet-1" || !Runs.Same(state.Text("RepoPath"), repo.Root)
                || !Runs.Same(Path.GetDirectoryName(path)!, Root) || state.Text("RunId") != Path.GetFileName(Root)
                || branch != state.Text("Branch") || reviewBase != state.Text("ReviewBase") || commit != state.Text("ReviewBaseCommit")
                || setting != state.Text("ReviewBaseSetting") || state.Text("ExecutionFingerprint").Length != 64
                || state.Text("ExecutionBinding") != Bind(state.Text("ExecutionFingerprint")))
                throw new InvalidDataException("Incompatible checkpoint. Check the program, profile, repository, branch and review base.");
            settings = state["ModelSettings"]!.Deserialize<ModelSettings>()!;
            config.RequireCompatibleTier(Arg("ModelTier"), settings);
            op = new Operator(state);
            _ = op.Data;
            _ = Work.Array("Orders");
            FindingLedger.Validate(Ledger);
            if (Arg("RequalifyExternalRefChange") is { } evidence)
            {
                var plan = repo.Requalify(state, path, evidence, Has("RequalificationDryRun"));
                if (plan.Text("Status") == "requalified")
                {
                    state["ActiveRoleCall"] = null;
                    state["Expected"] = state["RequalifiedCandidate"]!.DeepClone();
                    Retain();
                    state["LastFixerResult"] = null;
                    state["ActiveStrategy"] = null;
                    state["ActiveWorkIds"] = new JsonArray();
                    state["ActiveFixAttempt"] = 0;
                    state["CleanHead"] = "";
                    state["Status"] = "running";
                    state["BlockedReason"] = null;
                    Work["OverallAssessment"] = null;
                    Sessions.Remove("Fixer");
                    // Copying a large candidate may take time. Revalidate the
                    // evidence, receipt and unchanged source checkpoint first.
                    var verified = repo.Requalify(state, path, evidence, dryRun: true);
                    if (verified.Text("Status") != "already_requalified" ||
                        verified.Text("StateSha256") != plan.Text("StateSha256"))
                        throw new InvalidDataException("Requalification evidence changed during candidate backup.");
                    state["UpdatedAt"] = Stamp;
                    Write(path, state);
                }
                plan["ExitCode"] = 0;
                if (!Has("Json")) Console.WriteLine(plan);
                return plan;
            }
            if (state["RefFailure"] != null) throw new InvalidDataException("Unresolved Fixer ref failure. Check external ref requalification evidence.");
            if (interrupted == null && state["PendingCommit"] == null && repo.Head != Head)
                throw new InvalidDataException("Checkpoint HEAD changed. Restore the checkpoint HEAD or use --new on a clean branch.");
            if (state["Operator"]?["Pause"] is JsonObject pause)
            {
                repo.AssertUnchanged(pause.Object("Snapshot"));
                if (pause["Backup"] is JsonObject backup) repo.ValidateBackup(backup);
            }
            if (state["RetainedCandidate"] is JsonObject retained) repo.ValidateBackup(retained.Object("Backup"));
            if (state.Text("Status") == "completed" && fingerprint == state.Text("ExecutionFingerprint") &&
                (CleanGate || LessonsFinal) && GoalAccepted)
            {
                Check();
                return Result("completed", 0, "The completed checkpoint still matches the repository.");
            }
        }
        else
        {
            if (Has("RequalifyExternalRefChange")) throw new InvalidOperationException("No failed run to requalify.");
            if (!repo.Clean) throw new InvalidOperationException("A new run requires a clean repository and index.");
        }

        executable = CodexClient.Resolve(Arg("CodexPath") ?? "");
        var selection = fresh ? config.SelectTier(Arg("ModelTier")) : (settings.Tier, settings.Source);
        var probe = CodexClient.Probe(executable, selection.Tier == "Auto", stop.Token);
        if (!fresh) config.ValidateModels(settings, probe.Catalog);
        if (fresh)
        {
            settings = config.InitializeModels(selection, probe.Plan, probe.Catalog);
            var id = DateTime.UtcNow.ToString("yyyyMMddHHmmssfffffff", System.Globalization.CultureInfo.InvariantCulture) + "-" + Guid.NewGuid().ToString("N")[..8];
            var root = Path.Combine(parent, id);
            path = Path.Combine(root, "run-v1.json");
            var snapshot = repo.Snapshot();
            if (!repo.Clean || snapshot.Text("Branch") != branch) throw new InvalidOperationException("Repository changed during preflight.");
            var empty = System.Array.Empty<string>();
            state = Node(new
            {
                Format = "reviewloop-dotnet-1",
                RunId = id,
                RunRoot = root,
                RepoPath = repo.Root,
                Branch = branch,
                ReviewBase = reviewBase,
                ReviewBaseSetting = setting,
                ReviewBaseCommit = commit,
                ModelSettings = settings,
                Stage = "initialized",
                StartHead = snapshot.Text("Head"),
                CurrentHead = snapshot.Text("Head"),
                Expected = snapshot,
                ReviewCycle = 0,
                CleanPasses = 0,
                CreatedAt = Stamp,
                Operator = new { Version = 1, Requests = empty, Revisions = new { Reviewer = 0, Architect = 0, Fixer = 0 } },
                ArchitectWork = new { Revision = 0, Orders = empty },
                RoleCalls = empty,
                Sessions = new { },
                LoopCommits = empty,
                ActiveWorkIds = empty,
                ActiveFindingIds = empty,
                Critiques = empty
            }).AsObject();
            state["Ledger"] = FindingLedger.Load(ledger, repo.Root);
            Directory.CreateDirectory(root);
        }
        op = new Operator(state);
        if (!fresh && fingerprint != state.Text("ExecutionFingerprint"))
            RequalifyExecution(task != state.Text("TaskContext"));
        else if (Stage == "completed")
        {
            Stage = "clean_review";
            op.Data["Boundary"] = null;
        }
        if (!fresh && speed != state.Text("Speed")) Report($"Checkpoint speed changed: {state["Speed"]} -> {speed}.");
        state["Speed"] = speed;
        state["TaskContext"] = task;
        state["ExecutionFingerprint"] = fingerprint;
        state["ExecutionBinding"] = Bind(fingerprint);
        state["ReviewCyclesThisInvocation"] = 0;
        state["Status"] = "running";
        state["BlockedReason"] = null;
        if (session.Release != null) Report($"Explicit release of user pause {session.Release}.");
        op.Data["Pause"] = null;
        Save();
        session.Register(path);
        try
        {
            Report($"{config.Name} · {branch} · {settings.Tier} ({settings.Source}) · {speed} · base {reviewBase} · HEAD {Head}");
            foreach (var limit in probe.Limits) Report($"Usage: {limit.UsedPercent}% · reset {limit.ResetsAt}");
            GateRunner.Preflight(repo, config.HostGates);
            RecoverCall();
            return Drive();
        }
        catch (Exception ex)
        {
            // Never checkpoint a half-applied role result or transaction on error.
            state = Runs.Read(path).AsObject();
            if (state.Text("Status") is "paused" or "completed") throw;
            state["Status"] = "failed";
            state["BlockedReason"] = Plain(ex.Message);
            Write(path, state);
            return Result("failed", 2, ex.Message);
        }
    }

    void Check()
    {
        if (repo.Resolve(state.Text("ReviewBase")) != state.Text("ReviewBaseCommit"))
            throw new InvalidOperationException("Review base changed during the run.");
        repo.AssertUnchanged(state.Object("Expected"));
    }

    bool Pause(string at)
    {
        var due = op.Pauses(at);
        if (due.Length == 0) return false;
        bool pending = at == "CommitRecovery";
        if (!pending) Check();
        var snapshot = pending ? repo.Snapshot() : state.Object("Expected");
        var id = due.Any(r => r.Flag("UserPause")) ? Guid.NewGuid().ToString() : "";
        foreach (var r in due) { r["Status"] = "reached"; r["Reached"] = at; }
        op.Data["Pause"] = Node(new
        {
            RequestIds = due.Select(r => r.Text("Id")),
            At = at,
            Stage,
            UserPauseId = id,
            Snapshot = snapshot,
            Backup = repo.Clean ? null : repo.Backup(BackupPath)
        });
        repo.AssertUnchanged(snapshot);
        state["Status"] = "paused";
        Save();
        return true;
    }
}
