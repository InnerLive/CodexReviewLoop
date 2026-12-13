using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal sealed partial class Engine
{
    HostGate Targeted()
    {
        var test = state.Object("LastFixerResult").Object("targetedTest");
        return new("Targeted regression test", test.Text("executable"), test.Strings("arguments"), config.TargetedTestRepositoryChanges);
    }

    int Execute(HostGate gate)
    {
        Check();
        var recovery = new JsonObject();
        state["ActiveHostGateRecovery"] = recovery;
        var policy = gate.RepositoryChanges;
        var exit = GateRunner.Run(repo, recovery, Save, Root, gate.FilePath, gate.Arguments, policy.Mode, policy.PathRegex,
            config.InactivityTimeoutSeconds, stop.Token, Report, gate.Name, (result, path) =>
            {
                state["LastCommand"] = Node(new
                {
                    gate.Name,
                    result.ExitCode,
                    LogPath = path,
                    Excerpt = Plain(string.Join("\n", (result.Stdout + "\n" + result.Stderr).Split('\n').TakeLast(12)))
                });
            });
        state["ActiveHostGateRecovery"] = null;
        Check();
        return exit;
    }

    void Test()
    {
        var result = state.Object("LastFixerResult");
        if (result["targetedTest"].Flag("available"))
        {
            var gate = Targeted();
            var exit = Execute(gate);
            result["testExecution"] = Node(new { gate.FilePath, gate.Arguments, Passed = exit == 0, ExitCode = exit, Policy = gate.RepositoryChanges });
            if (exit != 0)
            {
                Reject($"Targeted regression test failed: {gate.FilePath} {string.Join(" ", gate.Arguments)}. Exit code {exit}. " +
                    (exit < 0 ? "Correct the executable." : state["LastCommand"].Text("Excerpt")), exit < 0);
                return;
            }
        }
        else Report("No targeted regression test available.");
        Stage = "tested";
    }

    bool Gates(bool repairable = false)
    {
        Check();
        foreach (var gate in config.HostGates)
        {
            var code = Execute(gate);
            if (code == 0) continue;
            var feedback = $"Host gate '{gate.Name}' failed with exit {code}. " + state["LastCommand"].Text("Excerpt");
            if (!repairable || code < 0) throw new InvalidOperationException(feedback);
            op.Data["Boundary"] = null;
            Reject(feedback);
            return false;
        }
        ValidateExecution();
        Check();
        return true;
    }

    internal static string Message(string prefix, JsonObject proposal, JsonObject fixer, JsonObject[] findings, string[] gates)
    {
        static string Line(string raw, int length = 300)
        {
            var text = Regex.Replace(Plain(raw), @"[\s\p{Cc}]+", " ").Trim();
            return text[..Math.Min(length, text.Length)].TrimEnd();
        }
        string First(int size, params string[] candidates) => candidates.Select(c => Line(c, size)).First(x => x != "");
        var subject = First(120, proposal.Text("subject"), fixer.Text("summary"), findings.FirstOrDefault().Text("Title"), "Resolve verified review findings");
        var rationale = First(1000, proposal.Text("rationale"), findings.Length == 1 ? findings[0].Text("Description") : "",
            findings.Length == 1 ? "Address the verified review finding." : "Address the verified review findings.");
        List<string> sections = [Line($"{Line(prefix, 200)}: {subject}", 200), rationale];
        void Section(string name, IEnumerable<string> values)
        {
            var items = values.Select(s => Line(s)).Where(s => s.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase);
            if (name == "Changes") items = items.DefaultIfEmpty(Line(fixer.Text("summary"))).Where(s => s != "").Take(8);
            var lines = string.Join("\n- ", items);
            if (lines != "") sections.Add(name + ":\n- " + lines);
        }
        Section("Changes", proposal.Strings("changes"));
        if (findings.Length > 1) Section("Findings addressed", findings.Select(f => f.Text("Title")));
        if (fixer["testExecution"].Flag("Passed") && fixer["testExecution"].Text("FilePath") != "") gates = ["Targeted regression test", .. gates];
        Section("Verified", gates);
        var message = string.Join("\n\n", sections);
        return message[..Math.Min(4000, message.Length)].TrimEnd();
    }

    void PrepareCommit()
    {
        if (!Gates(repairable: true)) return;
        var message = Message(config.CommitMessagePrefix, state.Object("Assessment").Object("commitMessage"),
            state.Object("LastFixerResult"), Findings.ToArray(), config.HostGates.Select(g => g.Name).ToArray());
        state["PendingCommit"] = Node(new { Before = state["Expected"], PreHead = Head, Message = message, Gates = config.HostGates });
        Stage = "committing";
    }

    sealed class ReassessmentNeeded : Exception;
    void Commit()
    {
        var pending = state.Object("PendingCommit");
        void Seal(Action advance)
        {
            using var guard = op.Lock();
            op.Import();
            if (op.Reassessment) throw new ReassessmentNeeded();
            ValidateExecution();
            if (repo.Resolve(state.Text("ReviewBase")) != state.Text("ReviewBaseCommit"))
                throw new InvalidDataException("Review base changed before commit.");
            advance();
        }
        var previous = pending.Text("PreHead");
        string head;
        try
        {
            if (repo.Head == previous && (op.Reassessment || !JsonNode.DeepEquals(pending["Gates"], Node(config.HostGates))))
                throw new ReassessmentNeeded();
            head = repo.Commit(pending, Save, config.AutoCommit, Seal, stop.Token);
        }
        catch (ReassessmentNeeded)
        {
            repo.Unstage(pending);
            state["PendingCommit"] = null;
            op.Data["Boundary"] = null;
            Stage = op.Reassessment ? "tested" : "verified";
            return;
        }
        var after = repo.Snapshot();
        if (after.Text("Head") != head || after.Text("Branch") != state.Text("Branch") || !repo.Clean)
            throw new InvalidDataException("Unexpected repository state after commit.");
        state["Expected"] = after;
        state["CurrentHead"] = head;
        if (pending.Flag("NeedsCurrentGates") || !JsonNode.DeepEquals(pending["Gates"], Node(config.HostGates))) Gates();
        if (head != previous)
        {
            RegisterVerifiedCommit(state, head);
            state["CleanPasses"] = 0;
            state["CleanHead"] = "";
            Report($"Commit {head} · {pending.Text("Message").Split('\n')[0]}");
        }
        else Report("Architect accepted the unchanged tree.");
        if (Lessons?.Text("Status") == "implementing")
        {
            Lessons["Status"] = "completed";
            Lessons["CompletedHead"] = head;
            state["NeedsReview"] = head != previous && Lessons.Flag("ReviewAfterCommit");
        }
        ResolveFindings("Architect accepted");
        ApplyAssessment();
        state["PendingCommit"] = null;
        state["RequiredFix"] = false;
        state["ActiveWorkIds"] = new JsonArray();
        state["ActiveFixAttempt"] = 0;
        op.Data["Boundary"] = null;
        Stage = "fix_committed";
    }
}
