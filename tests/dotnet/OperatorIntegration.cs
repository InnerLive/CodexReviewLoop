using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

// Real CLI, mailbox, Git and FakeCodex. Trigger interventions at a durable
// limit or a blocked external command so the tests do not depend on sleeps.
public sealed class OperatorIntegration
{
    static async Task<string> Active(Fixture f)
    {
        var list = JsonNode.Parse(await f.Cli(0, "list"))!.AsArray();
        return Assert.Single(list).Text("id");
    }

    static async Task<JsonObject> Status(Fixture f, string id) =>
        JsonNode.Parse(await f.Cli(0, "status", id))!.AsObject();

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(5)]
    public async Task CriticCoalescesAcrossPauseAndBudgetWithoutConsumingAReview(int threshold)
    {
        using var f = new Fixture();
        f.Configure(passes: 2, max: 1, critic: threshold);
        f.Queue(Clean);
        var first = await f.Run(4, "--task-context", "ORIGINAL_SCOPE");
        var id = await Active(f);
        var path = first.Text("StatePath");
        var a = await f.Cli(0, "critic", id, "ROOT_CAUSE");
        var b = await f.Cli(0, "critic", id, "SECOND_REQUEST");
        var evidence = await f.Cli(0, "message", id, "Reviewer", "SINGLE_REVIEW");
        await f.Cli(0, "pause", id, "AfterRole", "Pause before critique", "--agent");
        var before = File.ReadAllText(f.Profile);
        Assert.Equal(4, (await Status(f, id)).Array("Requests").Count);
        await f.Run(5);
        Assert.Equal(3, (await Status(f, id)).Array("Requests").Count);
        Assert.DoesNotContain(f.Calls, c => c.Text("schemaPath").Contains("critic-v2"));
        f.Configure(passes: 2, max: 0, critic: threshold);
        await f.Run(4);
        Assert.Equal(3, (await Status(f, id)).Array("Requests").Count);
        f.Configure(passes: 2, max: 1, critic: threshold);
        f.Queue(new { }, Clean);
        await f.Run();
        f.Drained();
        Assert.Equal(before, File.ReadAllText(f.Profile));
        var state = Runs.Read(path);
        Assert.Equal(2, state.Number("ReviewCycle"));
        Assert.Equal(1, state.Number("ReviewCyclesThisInvocation"));
        var critic = Assert.Single(state.Rows("RoleCalls"), c => c.Text("Role") == "Critic");
        Assert.Equal(1, critic.Number("CoveredReviewCount"));
        Assert.Equal(new[] { a, b }.Order(), critic.Strings("OperatorMessageIds").Order());
        var requests = state.Object("Operator").Rows("Requests").ToDictionary(r => r.Text("Id"));
        Assert.Equal("handled", requests[a].Text("Status"));
        Assert.Equal("handled", requests[b].Text("Status"));
        Assert.Equal("delivered", requests[evidence].Array("Deliveries")[0].Text("Status"));
        var prompt = Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("critic-v2")).Text("prompt");
        foreach (var value in new[] { "ROOT_CAUSE", "SECOND_REQUEST", a, b }) Assert.Contains(value, prompt);
        var reviews = f.Calls.Where(c => c.Text("callKind") == "review").ToArray();
        Assert.Equal(2, reviews.Length);
        Assert.DoesNotContain("SINGLE_REVIEW", string.Join(" ", reviews[0].Strings("arguments")));
        var args = string.Join(" ", reviews[1].Strings("arguments"));
        foreach (var value in new[] { "SINGLE_REVIEW", "Review evidence.", "ORIGINAL_SCOPE", "fixture-guidance" })
            Assert.Contains(value, args);
        Assert.DoesNotContain("Check sources.", args);
        Assert.DoesNotContain("Confirm tests.", args);
        Assert.Empty((await Status(f, id)).Array("Requests"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidCritiqueRecoversOnlyItsBoundRequestsAndPreservesLaterOnes(bool emitThread)
    {
        using var f = new Fixture();
        f.Configure(max: 0);
        f.Queue();
        var path = (await f.Run(4)).Text("StatePath");
        var id = await Active(f);
        var original = await f.Cli(0, "critic", id, "FIRST_CRITIQUE");
        f.Configure();
        var broken = new
        {
            emitThread,
            threadId = "original-thread",
            result = "{}",
            mutations = new[] { new { path = "README.txt", content = "forbidden edit" } }
        };
        // A threadless mutation must not be retried on a new thread.
        // Otherwise exhaust all three attempts with a malformed result.
        f.Queue(Enumerable.Repeat<object>(broken, emitThread ? 3 : 1).ToArray());
        await f.Run(2);
        f.Drained();
        Assert.Equal("before", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        var failed = Runs.Read(path);
        var active = failed.Object("ActiveRoleCall");
        Assert.Equal([original], active.Strings("OperatorMessageIds"));
        Assert.Equal("pending", Assert.Single(failed.Object("Operator").Rows("Requests")).Text("Status"));
        var late = await f.Cli(0, "critic", id, "LATE_CRITIQUE");
        f.Queue(new { }, new { }, Clean);
        await f.Run();
        f.Drained();
        var state = Runs.Read(path);
        var records = state.Rows("RoleCalls").Where(c => c.Text("Role") == "Critic" && c.Flag("Success")).ToArray();
        Assert.Equal(2, records.Length);
        Assert.Equal(active.Text("CallId"), records[0].Text("CallId"));
        Assert.NotEqual(records[0].Text("CallId"), records[1].Text("CallId"));
        Assert.Equal([original], records[0].Strings("OperatorMessageIds"));
        Assert.Equal([late], records[1].Strings("OperatorMessageIds"));
        var calls = f.Calls.Where(c => c.Text("schemaPath").Contains("critic-v2")).ToArray();
        Assert.Equal(emitThread ? 5 : 3, calls.Length);
        Assert.Equal(emitThread ? "original-thread" : "", calls[^2].Text("resumeThreadId"));
        Assert.Contains("FIRST_CRITIQUE", calls[^2].Text("prompt"));
        Assert.DoesNotContain("LATE_CRITIQUE", calls[^2].Text("prompt"));
        Assert.Contains("LATE_CRITIQUE", calls[^1].Text("prompt"));
        Assert.All(state.Object("Operator").Rows("Requests"), r => Assert.Equal("handled", r.Text("Status")));
    }

    [Fact]
    public async Task SealedCompletionRechecksArchitectEvidenceWithoutRepeatingReview()
    {
        using var f = new Fixture();
        f.Configure(wait: true);
        f.Queue(Clean);
        var running = f.Cli(0, [.. f.Options, "--json"]);
        string id;
        try
        {
            await Wait(f.Gate, running);
            id = await Active(f);
            await f.Cli(1, "message", id, "Fixer", "late ordinary message");
            await f.Cli(0, "critic", id, "FINAL_CRITIC");
            await f.Cli(0, "reassess", id, "DURING_COMPLETION");
            Assert.Equal(2, (await Status(f, id)).Array("Requests").Count);
        }
        finally
        {
            File.WriteAllText(f.Signal, "ok");
            await running;
        }
        f.Drained();
        Assert.Single(f.Calls, c => c.Text("callKind") == "review");
        Assert.Equal(2, f.Calls.Count(c => c.Text("phase") == "completion"));
        Assert.Single(f.Calls, c => c.Text("prompt").Contains("DURING_COMPLETION"));
        Assert.DoesNotContain(f.Calls, c => c.Text("schemaPath").Contains("critic-v2"));
        Assert.Equal(2, File.ReadAllLines(f.Gate).Length);
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        var state = Runs.Read(JsonNode.Parse(await running).Text("StatePath"));
        var critic = Assert.Single(state.Object("Operator").Rows("Requests"), r => r.Text("Kind") == "critic_request");
        Assert.Equal("superseded", critic.Text("Status"));
        await f.Cli(1, "reassess", id, "too late");
        Assert.Equal(critic.Text("Id"), await f.Cli(0, "critic", id, "FINAL_CRITIC", "--id", critic.Text("Id")));
    }

    [Theory]
    [InlineData("before-staging")]
    [InlineData("staged")]
    [InlineData("commit-object")]
    [InlineData("advanced")]
    public async Task StagedCommitDefersCritiqueAndLateMessagesUntilAfterHeadAdvancement(string phase)
    {
        using var f = new Fixture();
        f.Configure(auto: false);
        f.Queue(Finding, Advice, f.Repair(), Accept);
        var path = (await f.Run(2)).Text("StatePath");
        f.Drained();
        var saved = Runs.Read(path);
        var pending = saved.Object("PendingCommit");
        Assert.NotEmpty(f.Git("diff", "--cached", "--name-only"));
        // Recreate each durable boundary on the same verified candidate.
        // Only the last one has advanced the branch's actual HEAD.
        var head = f.Head;
        if (phase == "before-staging")
        {
            f.Git("restore", "--source=HEAD", "--staged", "--", ".");
            pending.Remove("Tree");
            pending.Remove("StagedIndex");
        }
        if (phase is "commit-object" or "advanced")
        {
            var candidate = f.Git("commit-tree", pending.Text("Tree"), "-p", head, "-m", pending.Text("Message"));
            pending["Commit"] = candidate;
            if (phase == "advanced")
            {
                f.Git("update-ref", "HEAD", candidate, head);
                head = candidate;
            }
        }
        Write(path, saved);
        var id = Runs.Id(path);
        await f.Cli(0, "critic", id, "AFTER_COMMIT");
        await f.Cli(0, "message", id, "Reviewer", "CHECK_COMMIT", "--required");
        await f.Cli(0, "pause", id, "BeforeCommit", "Inspect staged commit", "--agent");
        f.Configure();
        await f.Run(5);
        var pause = (await Status(f, id)).Object("Saved").Object("Pause");
        var halt = Assert.Single(pause.Rows("Requests"));
        Assert.Equal("CommitRecovery", halt.Text("Reached"));
        Assert.True(halt.Flag("Missed"));
        Assert.NotNull(Runs.Read(path)["PendingCommit"]);
        Assert.Equal(head, f.Git("rev-parse", "HEAD"));
        Assert.DoesNotContain(f.Calls, c => c.Text("schemaPath").Contains("critic-v2"));
        f.Queue(new { }, Clean);
        await f.Run();
        f.Drained();
        Assert.Null(Runs.Read(path)["PendingCommit"]);
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
        Assert.Empty(f.Git("status", "--porcelain"));
        Assert.Single(f.Calls, c => c.Text("prompt").Contains("AFTER_COMMIT"));
        Assert.Contains("CHECK_COMMIT", string.Join(" ", f.Calls.Last(c => c.Text("callKind") == "review").Strings("arguments")));
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        Assert.Single(File.ReadAllLines(f.Test));
    }

    [Theory]
    [InlineData("Fixer", true)]
    [InlineData("Fixer", false)]
    [InlineData("Reviewer", true)]
    [InlineData("Retained", false)]
    public async Task NewEvidenceInvalidatesAnAcceptedCandidateForItsRecipient(string recipient, bool required)
    {
        using var f = new Fixture();
        f.Queue(Finding, Advice, f.Repair(true), Accept);
        var running = f.Cli(5, [.. f.Options, "--json"]);
        string id;
        try
        {
            await Wait(f.Test, running);
            id = await Active(f);
            await f.Cli(0, "pause", id, "BeforeCommit", "Review candidate", "--agent");
        }
        finally
        {
            File.WriteAllText(f.Signal, "ok");
            await running;
        }
        f.Drained();
        Assert.Equal("verified", (await Status(f, id))["Saved"].Text("Phase"));
        Assert.False(File.Exists(f.Gate));
        Assert.Equal("fixed", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        const string text = "NEW_RECIPIENT_EVIDENCE";
        var target = recipient == "Retained" ? "Reviewer" : recipient;
        string[] options = required || recipient == "Retained" ? ["--required"] : [];
        var request = await f.Cli(0, ["message", id, target, text, .. options]);
        var path = JsonNode.Parse(await running).Text("StatePath");
        if (target == "Reviewer")
        {
            f.Configure(max: 0);
            await f.Run(4);
            var limited = Runs.Read(path);
            Assert.NotNull(limited["RetainedCandidate"]);
            Assert.Equal("pending", (await Status(f, id)).Rows("Requests").Single(r => r.Text("Id") == request).Text("Status"));
            Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
            Assert.Equal("fixed", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
            f.Configure();
            if (recipient == "Retained")
            {
                await f.Cli(0, "message", id, "Fixer", "ORDINARY_FIXER_EVIDENCE");
                f.Queue(Clean, f.Repair(text: "revised"), Accept, Clean);
            }
            else
            {
                await f.Cli(0, "reassess", id, "RETAINED_COUNTERCHECK");
                f.Queue(Clean, Accept, Clean);
            }
        }
        else f.Queue(f.Repair(text: "revised"), Accept, Clean);
        await f.Run();
        f.Drained();
        var state = Runs.Read(path);
        Assert.Null(state["RetainedCandidate"]);
        var receipt = state.Object("Operator").Rows("Requests").Single(r => r.Text("Id") == request);
        var delivery = Assert.Single(receipt.Rows("Deliveries"));
        Assert.Equal("delivered", delivery.Text("Status"));
        Assert.Equal(target, delivery.Text("Role"));
        Assert.Single(f.Calls, c => c.Text("prompt").Contains(text) || string.Join(" ", c.Strings("arguments")).Contains(text));
        if (recipient == "Retained") Assert.Single(f.Calls, c => c.Text("prompt").Contains("ORDINARY_FIXER_EVIDENCE"));
        if (recipient == "Reviewer") Assert.Single(f.Calls, c => c.Text("prompt").Contains("RETAINED_COUNTERCHECK"));
        Assert.Equal(recipient == "Reviewer" ? 1 : 2, f.Calls.Count(c => c.Text("schemaPath").Contains("fixer-result")));
        Assert.Equal(recipient == "Reviewer" ? "fixed" : "revised", f.Git("show", "HEAD:README.txt"));
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
        Assert.Empty(f.Git("status", "--porcelain"));
    }

    static JsonNode AcceptWithoutOrders()
    {
        var acceptance = Node(Accept);
        var result = JsonNode.Parse(acceptance.Text("result"))!;
        result["workOutcomes"] = new JsonArray();
        acceptance["result"] = result.ToJsonString();
        return acceptance;
    }

    [Fact]
    public async Task RequiredEvidenceReachesAllRecipientsBeforeCleanCompletion()
    {
        using var f = new Fixture();
        f.Configure(max: 0);
        f.Queue();
        var path = (await f.Run(4)).Text("StatePath");
        var id = Runs.Id(path);
        await f.Cli(0, "message", id, "Architect,Reviewer,Fixer", "ALL_RECIPIENTS", "--required");
        f.Configure();
        f.Queue(Clean, f.Repair(), AcceptWithoutOrders(), Clean);
        await f.Run();
        f.Drained();
        var state = Runs.Read(path);
        var receipts = Assert.Single(state.Object("Operator").Rows("Requests")).Rows("Deliveries").ToArray();
        Assert.Equal(3, receipts.Length);
        foreach (var receipt in receipts)
        {
            Assert.Equal("delivered", receipt.Text("Status"));
            var call = Assert.Single(state.Rows("RoleCalls"), c => c.Text("CallId") == receipt.Text("CallId"));
            Assert.Equal(receipt.Text("Role"), call.Text("Role"));
        }
        Assert.Equal(3, f.Calls.Count(c => c.Text("prompt").Contains("ALL_RECIPIENTS") ||
            string.Join(" ", c.Strings("arguments")).Contains("ALL_RECIPIENTS")));
        Assert.Equal("completed", state.Text("Status"));
    }

    [Fact]
    public async Task ReassessmentDuringAdviceAndFailedTestPrecedesTheNextFixer()
    {
        using var f = new Fixture();
        f.Configure(max: 0);
        f.Queue();
        var path = (await f.Run(4)).Text("StatePath");
        var id = Runs.Id(path);
        await f.Cli(0, "reassess", id, "EARLY_ONE");
        await f.Cli(0, "reassess", id, "EARLY_TWO");
        var advice = Node(Advice);
        advice["signalPath"] = f.FileAt("advice-started");
        advice["waitForPath"] = f.FileAt("continue-advice");
        var fix = Node(f.Repair());
        var result = JsonNode.Parse(fix.Text("result"))!;
        result["targetedTest"] = Node(new { available = true, executable = "git", arguments = new[] { "diff", "--exit-code" } });
        fix["result"] = result.ToJsonString();
        fix["signalPath"] = f.FileAt("fix-started");
        fix["waitForPath"] = f.FileAt("continue-fix");
        var revised = Node(Advice);
        revised["result"] = revised.Text("result").Replace("fixture-approach", "REVISED_APPROACH");
        f.Configure(attempts: 2);
        f.Queue(Finding, advice, Advice, fix, revised, f.Repair(text: "corrected"), Accept, Clean);
        var running = f.Cli(0, [.. f.Options, "--json"]);
        try
        {
            await Wait(f.FileAt("advice-started"), running);
            await f.Cli(0, "reassess", id, "DURING_ADVICE");
            File.WriteAllText(f.FileAt("continue-advice"), "ok");
            await Wait(f.FileAt("fix-started"), running);
            await f.Cli(0, "reassess", id, "FAILED_TEST_COUNTERCHECK");
        }
        finally
        {
            File.WriteAllText(f.FileAt("continue-advice"), "ok");
            File.WriteAllText(f.FileAt("continue-fix"), "ok");
            await running;
        }
        f.Drained();
        var calls = f.Calls.Where(c => c.Text("phase") == "").ToArray();
        Assert.Contains("EARLY_ONE", calls[1].Text("prompt"));
        Assert.Contains("EARLY_TWO", calls[1].Text("prompt"));
        Assert.Contains("DURING_ADVICE", calls[2].Text("prompt"));
        Assert.EndsWith("fixer-result-v3.schema.json", calls[3].Text("schemaPath"));
        Assert.EndsWith("architecture-advice-v3.schema.json", calls[4].Text("schemaPath"));
        Assert.Contains("FAILED_TEST_COUNTERCHECK", calls[4].Text("prompt"));
        Assert.EndsWith("fixer-result-v3.schema.json", calls[5].Text("schemaPath"));
        Assert.Contains("REVISED_APPROACH", calls[5].Text("prompt"));
        Assert.Equal(2, calls.Count(c => c.Text("schemaPath").Contains("fixer-result")));
        Assert.Equal("corrected", f.Git("show", "HEAD:README.txt"));
        var receipts = Runs.Read(path).Object("Operator").Rows("Requests").ToArray();
        Assert.Equal(4, receipts.Length);
        Assert.All(receipts, r => Assert.Equal("delivered", Assert.Single(r.Rows("Deliveries")).Text("Status")));
    }

    [Theory]
    [InlineData("staged")]
    [InlineData("interrupted-unstage")]
    [InlineData("commit-object")]
    public async Task PendingCommitReassessmentRetainsTheTreeAndRerunsOnlyAssessmentAndGates(string phase)
    {
        using var f = new Fixture();
        f.Configure(auto: false);
        f.Queue(Finding, Advice, f.Repair(), Accept);
        var path = (await f.Run(2)).Text("StatePath");
        f.Drained();
        var before = Runs.Read(path).Object("PendingCommit");
        Assert.Equal(f.Head, before.Text("PreHead"));
        var tree = f.Git("write-tree");
        Assert.Equal(tree, before.Text("Tree"));
        var id = Runs.Id(path);
        await f.Cli(0, "reassess", id, "LATE_NEW_FACT");
        if (phase == "interrupted-unstage")
        {
            // Simulate process loss after rolling back the index but before
            // the checkpoint can retire the superseded transaction.
            f.Git("restore", "--source=HEAD", "--staged", "--", ".");
            Assert.Empty(f.Git("diff", "--cached", "--name-only"));
        }
        else
        {
            if (phase == "commit-object")
            {
                var state = Runs.Read(path);
                state["PendingCommit"]!["Commit"] = f.Git("commit-tree", tree, "-p", f.Head, "-m", before.Text("Message"));
                Write(path, state);
            }
            await f.Cli(0, "pause", id, "AfterRole", "Inspect staged work", "--agent");
            await f.Run(5);
            Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
            Assert.Equal(tree, f.Git("write-tree"));
        }
        f.Configure();
        f.Queue(Accept, Clean);
        await f.Run();
        f.Drained();
        var after = Runs.Read(path);
        Assert.Null(after["PendingCommit"]);
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        Assert.Single(File.ReadAllLines(f.Test));
        Assert.Equal(2, File.ReadAllLines(f.Gate).Length);
        Assert.Equal(2, f.Calls.Count(c => c.Text("schemaPath").Contains("architecture-assessment")));
        Assert.Single(f.Calls, c => c.Text("prompt").Contains("LATE_NEW_FACT"));
        Assert.Equal(tree, f.Git("rev-parse", "HEAD^{tree}"));
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
    }

    [Fact]
    public async Task SealedBeforeGatesDefersLateEvidenceAcrossRecovery()
    {
        using var f = new Fixture();
        f.Configure(auto: false);
        f.Queue(Finding, Advice, f.Repair(), Accept);
        var path = (await f.Run(2)).Text("StatePath");
        var stopped = Runs.Read(path);
        // Recreate an interruption after the cutoff but before running gates.
        new Repository(f.Repo).Unstage(stopped.Object("PendingCommit"));
        stopped["PendingCommit"] = null;
        stopped["Stage"] = "verified";
        Write(path, stopped);
        Assert.Equal("commit", stopped["Operator"]!["Boundary"].Text("Kind"));
        Assert.Null(stopped["PendingCommit"]);
        await f.Cli(0, "message", Runs.Id(path), "Fixer", "AFTER_PRE_GATE_CUTOFF", "--required");
        f.Configure();
        f.Queue(f.Repair(mutate: false), AcceptWithoutOrders(), Clean);
        await f.Run();
        f.Drained();
        var fixers = f.Calls.Where(c => c.Text("schemaPath").Contains("fixer-result")).ToArray();
        Assert.Equal(2, fixers.Length);
        Assert.DoesNotContain("AFTER_PRE_GATE_CUTOFF", fixers[0].Text("prompt"));
        Assert.Contains("AFTER_PRE_GATE_CUTOFF", fixers[1].Text("prompt"));
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
        Assert.Single(Runs.Read(path).Array("LoopCommits"));
    }

    [Fact]
    public async Task SavedAssessmentSurvivesProcessRestartWithoutRepeatingArchitect()
    {
        using var f = new Fixture();
        f.Queue(Finding, Advice, f.Repair(true), Accept);
        var running = f.Cli(5, [.. f.Options, "--json"]);
        try
        {
            await Wait(f.Test, running);
            var id = await Active(f);
            await f.Cli(0, "reassess", id, "RECOVER_ASSESSMENT");
            await f.Cli(0, "pause", id, "BeforeCommit", "Inspect", "--agent");
        }
        finally
        {
            File.WriteAllText(f.Signal, "ok");
            await running;
        }
        f.Drained();
        var path = JsonNode.Parse(await running).Text("StatePath");
        var saved = Runs.Read(path);
        var op = saved.Object("Operator");
        var calls = saved.Array("RoleCalls");
        var completed = calls[^1]!.AsObject();
        Assert.Equal("assessment", completed.Text("Phase"));
        var delivery = Assert.Single(op.Rows("Requests").Single(r => r.Text("Kind") == "architect_reassessment").Rows("Deliveries"));
        Assert.Equal(completed.Text("CallId"), delivery.Text("CallId"));
        // Recreate the boundary immediately after persisting the result and
        // before registration, delivery and stage transition can be saved.
        calls.RemoveAt(calls.Count - 1);
        saved["PreparedRoleResult"] = completed;
        saved["Stage"] = "tested";
        saved["Status"] = "running";
        saved["Assessment"] = null;
        op["Pause"] = null;
        delivery["CallId"] = "";
        delivery["Status"] = "pending";
        Write(path, saved);
        f.Queue(Clean);
        await f.Run();
        f.Drained();
        var final = Runs.Read(path);
        Assert.Null(final["PreparedRoleResult"]);
        Assert.Single(final.Rows("RoleCalls"), c => c.Text("CallId") == completed.Text("CallId"));
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("architecture-assessment"));
        Assert.Single(f.Calls, c => c.Text("prompt").Contains("RECOVER_ASSESSMENT"));
        var delivered = final.Object("Operator").Rows("Requests").Single(r => r.Text("Kind") == "architect_reassessment");
        Assert.Equal("delivered", Assert.Single(delivered.Rows("Deliveries")).Text("Status"));
    }

    static async Task<string> Interrupt(Fixture f, bool duringFix)
    {
        var plan = Node(f.Repair(!duringFix, "saved candidate"));
        if (duringFix)
        {
            plan["threadId"] = "original-fixer-thread";
            plan["hangMs"] = 120000;
        }
        f.Queue(Finding, Advice, plan);
        var info = new ProcessStartInfo(Exe)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        EnvironmentFor(info, f.Home);
        foreach (var arg in f.Options) info.ArgumentList.Add(arg);
        using var worker = Process.Start(info)!;
        var output = worker.StandardOutput.ReadToEndAsync();
        var errors = worker.StandardError.ReadToEndAsync();
        try
        {
            await Wait(duringFix ? Path.Join(f.Repo, "added.txt") : f.Test, output);
            var id = await Active(f);
            var path = Runs.Read(Path.Join(f.Home, "index", id + ".json")).Text("Path");
            if (duringFix)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
                while (Runs.Read(path)["ActiveRoleCall"].Text("ThreadId") != "original-fixer-thread")
                    await Task.Delay(50, timeout.Token);
                await f.Cli(0, "reassess", id, "INTERRUPTED_FIXER");
            }
            else Assert.NotNull(Runs.Read(path)["LastFixerResult"]);
            await f.Cli(0, "pause", id, "AfterRole", "Halt after recovery", "--agent");
            Assert.False(worker.HasExited);
            return path;
        }
        finally
        {
            if (!worker.HasExited) worker.Kill(entireProcessTree: true);
            await worker.WaitForExitAsync();
            await Task.WhenAll(output, errors);
        }
    }

    [Fact]
    public async Task ProcessDeathAfterSavingFixerResultDoesNotRepeatFixer()
    {
        using var f = new Fixture();
        var path = await Interrupt(f, false);
        Assert.Equal("saved candidate", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        File.WriteAllText(f.Signal, "ok");
        await f.Run(5);
        var paused = Runs.Read(path);
        Assert.Equal("paused", paused.Text("Status"));
        Assert.Equal("reached", Assert.Single(paused.Object("Operator").Rows("Requests")).Text("Status"));
        f.Queue(Accept, Clean);
        await f.Run();
        f.Drained();
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        Assert.Equal("saved candidate", f.Git("show", "HEAD:README.txt"));
    }

    [Fact]
    public async Task InterruptedFixerRemainsSuspendedThroughFailedReassessment()
    {
        using var f = new Fixture();
        var path = await Interrupt(f, true);
        f.Queue(new { exitCode = 1, stderr = "fixture error" });
        await f.Run(2);
        f.Drained();
        var state = Runs.Read(path);
        var op = state.Object("Operator");
        Assert.Equal("original-fixer-thread", op["InterruptedFixerCall"].Text("ThreadId"));
        var pending = op.Rows("Requests").Single(r => r.Text("Kind") == "architect_reassessment");
        Assert.Equal("pending", Assert.Single(pending.Rows("Deliveries")).Text("Status"));
        Assert.Equal("pending", op.Rows("Requests").Single(r => r.Text("Kind") == "pause").Text("Status"));
        var file = Path.Join(f.Repo, "README.txt");
        Assert.Equal("saved candidate", File.ReadAllText(file));
        File.WriteAllText(file, "external change");
        await f.Run(2);
        Assert.Equal("external change", File.ReadAllText(file));
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        File.WriteAllText(file, "saved candidate");
        f.Queue(Advice);
        await f.Run(5);
        f.Drained();
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        Assert.Contains("INTERRUPTED_FIXER", f.Calls.Last().Text("prompt"));
        f.Queue(f.Repair(text: "recovered"), Accept, Clean);
        await f.Run();
        f.Drained();
        var fixers = f.Calls.Where(c => c.Text("schemaPath").Contains("fixer-result")).ToArray();
        Assert.Equal(2, fixers.Length);
        Assert.Equal("original-fixer-thread", fixers[1].Text("resumeThreadId"));
        Assert.Equal("recovered", f.Git("show", "HEAD:README.txt"));
        op = Runs.Read(path).Object("Operator");
        Assert.Null(op["InterruptedFixerCall"]);
        pending = op.Rows("Requests").Single(r => r.Text("Kind") == "architect_reassessment");
        Assert.Equal("delivered", Assert.Single(pending.Rows("Deliveries")).Text("Status"));
    }
}
