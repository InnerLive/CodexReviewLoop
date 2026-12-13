using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal sealed partial class Engine
{
    string Guidance => Arg("ReviewerInstructions") ?? config.ReviewerInstructions;
    JsonObject Sessions => state.Object("Sessions");
    string RecoveryPointer => Path.Combine(Runs.Home, "analysis-" + Runs.Id(repo.Root) + ".json");
    JsonObject? LatestCritique => state.Rows("Critiques").LastOrDefault();

    // Keep the branch inventory and the current (possibly untracked) candidate
    // together. The Architect inspects the actual worktree, never an inline diff.
    JsonObject RepositoryContext(bool includeCommits = false)
    {
        var reviewBaseCommit = state.Text("ReviewBaseCommit");
        var branchPaths = repo.Git("diff", "--name-only", "-z", $"{reviewBaseCommit}...{Head}", "--")
            .Split('\0', StringSplitOptions.RemoveEmptyEntries);
        return Node(new
        {
            repositoryRoot = repo.Root,
            branch = state.Text("Branch"),
            reviewBase = state.Text("ReviewBase"),
            reviewBaseCommit,
            head = Head,
            changedPaths = branchPaths.Union(state.Object("Expected").Strings("Paths"), StringComparer.Ordinal).Order(StringComparer.Ordinal),
            commitMessages = includeCommits ? Plain(repo.Git("log", "--format=%H %B", $"{reviewBaseCommit}..{Head}", "--")) : "",
            runStatePath = path
        }).AsObject();
    }

    internal static string Prompt(string name, params (string Key, object? Value)[] values)
    {
        var template = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "prompts", name + ".md"));
        return Regex.Replace(template, @"\{\{([A-Z_]+)\}\}", m =>
        {
            var pair = values.SingleOrDefault(v => v.Key == m.Groups[1].Value);
            if (pair.Key == null) throw new InvalidDataException("Missing prompt placeholder " + m.Groups[1].Value);
            var value = pair.Value;
            return value is string s ? s : value == null ? "null" : Node(value).ToJsonString();
        }).Trim();
    }

    internal static string Instructions(string role, JsonObject state, string guidance, HostGate[] hostGates, JsonObject[] requests)
    {
        var hint = Prompt("shell-command-hint");
        var parts = new List<string>();
        if (role == "Reviewer") parts.Add((guidance + "\n" + hint).Trim());
        else
        {
            parts.Add(Prompt("developer-common", ("SHELL_COMMAND_HINT", hint)));
            if (role is not ("ReviewClassifier" or "Critic"))
                parts.Add(Prompt("developer-host-gates", ("HOST_GATES", string.Join("\n", hostGates
                    .Select(g => $"- {g.Name}: {g.FilePath} {string.Join(" ", g.Arguments)}".TrimEnd()).DefaultIfEmpty("- None configured.")))));
            parts.Add(Prompt("developer-" + (role switch { "ReviewClassifier" => "review-classifier", "LessonsLearned" => "lessons-learned", _ => role.ToLowerInvariant() })));
        }
        if (role != "ReviewClassifier")
        {
            var architecture = state.Object("ArchitectWork");
            var selected = state.Strings("ActiveWorkIds").ToHashSet(StringComparer.Ordinal);
            var work = architecture.Rows("Orders").Where(o => o.Text("status") == "open" && (role != "Fixer" || selected.Contains(o.Text("id"))))
                .Select(o => o.Pick("id", "objective", "doneWhen"));
            parts.Add(Prompt("architecture-context", ("WORK", new
            {
                taskContext = state.Text("TaskContext"),
                goal = architecture["Goal"]?.Pick("statement", "sources", "uncertainties"),
                openWork = work
            })));
        }
        if (role is "Architect" or "Reviewer" or "Fixer" && state.Rows("Critiques").LastOrDefault() is { } critic)
            parts.Add(Prompt("critic-feedback", ("CRITIC_ID", critic.Text("CallId")), ("COVERED_REVIEWS", critic["CoveredReviewCount"]),
                ("FEEDBACK", critic["StructuredResult"].Text(role.ToLowerInvariant() + "Feedback"))));
        if (requests.Length > 0 && role != "Critic")
            parts.Add(Prompt("operator-message", ("MESSAGES", string.Join("\n", requests.Select(r =>
                $"{r["Id"]}{(r.Text("Kind") == "architect_reassessment" ? " (Architect reassessment)" : "")}: {r["Message"]}")))));
        return string.Join("\n\n", parts);
    }

    void ValidateExecution()
    {
        if (config.Fingerprint(state.Text("ReviewBaseSetting"), Arg("ReviewerInstructions"), state.Text("TaskContext"))
            != state.Text("ExecutionFingerprint")) throw new InvalidOperationException("The execution fingerprint changed during the run.");
    }

    void VerifyRole(JsonObject active)
    {
        var before = active.Object("Before");
        if (active.Text("Role") == "Fixer")
        {
            try { repo.AssertUnchanged(before, true); }
            catch
            {
                repo.RecordRefFailure(state, before, active.Text("CallId"), Root);
                Save();
                throw;
            }
            repo.NormalizeFixerIndex(before);
            state["Expected"] = repo.Snapshot();
            repo.AssertUnchanged(before, true);
        }
        else
        {
            if (active["Backup"] is JsonObject backup) repo.Restore(backup);
            repo.AssertUnchanged(before);
        }
    }

    void RecoverCall()
    {
        if (state["ActiveHostGateRecovery"] is JsonObject recovery && recovery.Count > 0)
        {
            var gate = Stage == "testing" ? Targeted() : config.HostGates.Single(g => g.Name == recovery.Text("Name"));
            GateRunner.Recover(repo, recovery, Save, gate.FilePath, gate.Arguments, gate.RepositoryChanges.Mode, gate.RepositoryChanges.PathRegex, gate.Name);
            state["ActiveHostGateRecovery"] = null;
        }
        if (state["ActiveRoleCall"] is JsonObject active)
        {
            if (active["Backup"] is JsonObject backup && !File.Exists(RecoveryPointer))
            {
                repo.ValidateBackup(backup);
                repo.AssertUnchanged(active.Object("Before"));
            }
            else
            {
                VerifyRole(active);
                if (active["Backup"] != null) File.Delete(RecoveryPointer);
            }
            var role = active.Text("Role");
            if (role != "Reviewer" && active.Text("ThreadId") != "") Sessions[role] = active.Text("ThreadId");
            if (role == "Fixer")
            {
                state["PartialFixRecovery"] = repo.Backup(BackupPath);
                state["Feedback"] = Prompt("resume-interrupted-role", ("ROLE", role));
            }
            state["Interrupted"] = active.Pick("Role", "Phase", "CallId", "OperatorMessageIds", "ThreadId", "Model", "Thinking");
            state["ActiveRoleCall"] = null;
            Save();
        }
        if (state["PendingCommit"] == null) Check();
    }

    // The caller commits the result, delivery and next stage in one Save.
    JsonObject Call(string role, string phase, string schema = "", string prompt = "")
    {
        ValidateExecution();
        Check();
        bool native = role == "Reviewer";
        JsonObject? preview = null;
        void Validate(JsonObject value)
        {
            if (role == "Architect") preview = Preview(Work, value, phase, state.Strings("ActiveWorkIds"),
                state.Array("ActiveFindingIds").Count == 0 && Stage == "planning" && !state.Flag("RequiredFix"));
        }
        JsonObject Apply(JsonObject result)
        {
            if (preview != null) state["ArchitectWork"] = preview;
            if (role == "Critic") Sessions.Remove("Critic");
            if (state["Interrupted"].Text("Phase") == phase) state["Interrupted"] = null;
            state.Remove("PreparedRoleResult");
            state.Array("RoleCalls").Add(result);
            op.Deliver(role, result.Text("CallId"), result.Strings("OperatorMessageIds"));
            if (result["StructuredResult"].Text("summary") is { Length: > 0 } summary) Report($"{role}: {summary}");
            return result;
        }
        if (state["PreparedRoleResult"] is JsonObject saved)
        {
            if (saved.Text("Phase") != phase || saved.Text("Role") != role || !saved.Flag("Success")
                || saved.Number("ReviewCycle") != Cycle || saved.Text("RepositoryHead") != Head)
                throw new InvalidDataException("Prepared role result does not match the pending transition.");
            if (native)
            {
                if (saved["FinalMessage"] is not JsonValue message || !message.TryGetValue<string>(out var text)
                    || NativeReview.Classify(text).Classification == "invalid")
                    throw new InvalidDataException("Prepared native review result is invalid.");
            }
            else
            {
                var value = saved.Object("StructuredResult");
                CodexClient.Validate(value, Path.Combine(AppContext.BaseDirectory, "schemas", schema + ".schema.json"));
                Validate(value);
            }
            return Apply(saved);
        }
        var interrupted = state["Interrupted"];
        var continuing = interrupted.Text("Phase") == phase;
        var id = continuing ? interrupted.Text("CallId") : Guid.NewGuid().ToString("N");
        string thread = role == "Critic" && !continuing || native ? "" : Sessions.Text(role);
        var due = op.Due(role, phase).ToArray();
        if (role == "Critic" && continuing) due = due.Where(r => interrupted!.Strings("OperatorMessageIds").Contains(r.Text("Id"))).ToArray();
        var ids = due.Select(r => r.Text("Id")).ToArray();
        var instructions = Instructions(role, state, Guidance, config.HostGates, due);
        if (!native)
        {
            prompt = instructions + "\n\n" + prompt;
            instructions = "";
        }
        var model = continuing ? new RoleModel(interrupted.Text("Model"), interrupted.Text("Thinking")) : config.Role(role, settings);
        var active = Node(new
        {
            Role = role,
            Phase = phase,
            CallId = id,
            ThreadId = thread,
            StartedAt = Stamp,
            OperatorMessageIds = ids,
            model.Model,
            model.Thinking,
            Before = state["Expected"],
            Backup = role is "Reviewer" or "Critic" ? repo.Backup(BackupPath) : null
        }).AsObject();
        state["ActiveRoleCall"] = active;
        Save();
        Check();
        if (active["Backup"] != null) Write(RecoveryPointer, Node(new { Path = path, CallId = id }));
        File.WriteAllText(Path.Combine(Root, CodexClient.ArtifactStem(id, role) + ".instructions.txt"), Plain(native ? instructions : prompt));
        var request = new CodexRequest(role, repo.Root, model.Model, model.Thinking, prompt, Root, state.Text("Speed"),
            native ? "Review" : thread.Length == 0 ? "Exec" : "Resume", thread, native ? state.Text("ReviewBase") : "",
            schema == "" ? "" : Path.Combine(AppContext.BaseDirectory, "schemas", schema + ".schema.json"), executable,
            CallId: id, DeveloperInstructions: instructions, InactivityTimeoutSeconds: config.InactivityTimeoutSeconds,
            OnThreadStarted: t => { active["ThreadId"] = t; Save(); }, ValidateStructuredResult: Validate, Status: Report,
            OutputMode: output, HeartbeatSeconds: heartbeat, BeforeRetry: () => { VerifyRole(active); ValidateExecution(); });
        CodexResult call;
        try { call = CodexClient.Invoke(request, stop.Token); }
        finally
        {
            VerifyRole(active);
            if (active["Backup"] != null) File.Delete(RecoveryPointer);
        }
        ValidateExecution();
        var record = Node(call).AsObject();
        record.Remove("Arguments");
        record["Phase"] = phase;
        if (role is "Architect" or "Reviewer" or "Fixer") record["CriticId"] = LatestCritique.Text("CallId");
        record["RepositoryHead"] = Head;
        record["Attempt"] = state.Number("ActiveFixAttempt");
        record["Correction"] = state.Number("Correction");
        record["OperatorMessageIds"] = Node(ids);
        record["ReviewCycle"] = Cycle;
        record["OperatorRevision"] = op.Data.Object("Revisions").Number(role);
        if (!native && call.ThreadId != "" && role != "Critic") Sessions[role] = call.ThreadId;
        if (!call.Success)
        {
            state.Array("RoleCalls").Add(record);
            if (role != "Critic") state["ActiveRoleCall"] = null;
            if (role == "Fixer" && (CodexClient.Retryable(call.FailureKind) || call.FailureKind is "unsafe_partial_mutation" or "invalid_structured_output"))
            {
                state["PartialFixRecovery"] = repo.Backup(BackupPath);
                if (state.Number("Correction") == 0)
                {
                    Sessions.Remove("Fixer");
                    state["Correction"] = 1;
                    state["Feedback"] = Prompt("fixer-partial-recovery", ("FAILURE_REASON", call.FailureReason));
                }
                else Retain();
                Save();
                return record;
            }
            Save();
            throw new InvalidOperationException($"{role} failed ({call.FailureKind}): {call.FailureReason}");
        }
        if (native && NativeReview.Classify(call.FinalMessage).Classification == "invalid")
        {
            record["Success"] = false;
            record["FailureKind"] = "invalid_output";
            state.Array("RoleCalls").Add(record);
            state["ActiveRoleCall"] = null;
            Save();
            throw new InvalidDataException("The native Reviewer returned a technical failure result.");
        }
        state["ActiveRoleCall"] = null;
        state["PreparedRoleResult"] = record;
        Save();
        return Apply(record);
    }
}
