using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public sealed class RecoveryTests
{
    static JsonObject Plan(object item) => JsonNode.Parse(Node(item).Text("result"))!.AsObject();

    [Fact]
    public async Task FailedTargetedTestCannotBeReusedOnCleanRetainedReview()
    {
        using var f = new Fixture();
        f.Configure(max: 1);
        var repair = Node(f.Repair());
        var result = Plan(f.Repair());
        result["targetedTest"]!["arguments"] = Node(new[] { "gate", f.Test, "--fail" });
        repair["result"] = result.ToJsonString();
        f.Queue(Finding, Advice, repair, Clean);
        var path = (await f.Run(4)).Text("StatePath");
        var first = Runs.Read(path);
        Assert.NotNull(first["RetainedCandidate"]);
        Assert.False(first["LastFixerResult"]!["testExecution"].Flag("Passed"));
        await f.Run(4);
        f.Drained();
        Assert.Equal(2, File.ReadAllLines(f.Test).Length);
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        Assert.False(File.Exists(f.Gate));
        Assert.DoesNotContain(f.Calls, c => c.Text("schemaPath").Contains("assessment"));
    }

    [Fact]
    public async Task RejectedChangesKeepTheirIdentityUntilTheNextReview()
    {
        using var f = new Fixture();
        f.Configure(max: 1);
        f.Queue(Finding, Advice, f.Repair(), Reject);
        var result = await f.Run(4);
        var file = Path.Join(f.Repo, "added.txt");
        File.WriteAllText(file, "concurrent");
        var failed = await f.Run(2);
        Assert.Contains("Fingerprint", failed.Text("Reason"));
        Assert.Equal("concurrent", File.ReadAllText(file));
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        Assert.Single(f.Calls, c => c.Text("callKind") == "review");
        Assert.NotNull(Runs.Read(result.Text("StatePath"))["RetainedCandidate"]);
        f.Drained();
    }

    [Fact]
    public async Task PartialFixRecoveryCanFailWithoutDiscardingThePatch()
    {
        using var f = new Fixture();
        f.Configure(max: 1);
        var partial = new
        {
            result = "partial",
            emitThread = false,
            mutations = new[] { new { path = "README.txt", content = "partial" } }
        };
        var retry = new { skipResult = true, emitThread = false, mutations = new[] { new { path = "added.txt", content = "continued" } } };
        f.Queue(Finding, Advice, partial, retry);
        var run = await f.Run(4);
        Assert.Equal("partial", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        Assert.Equal("continued", File.ReadAllText(Path.Join(f.Repo, "added.txt")));
        var state = Runs.Read(run.Text("StatePath"));
        Assert.NotNull(state["RetainedCandidate"]);
        Assert.Null(state["LastFixerResult"]);
        Assert.Equal(2, f.Calls.Count(c => c.Text("schemaPath").Contains("fixer-result")));
        Assert.Equal("exec", f.Calls.Last().Text("callKind"));
        Assert.Contains("Technical failure", f.Calls.Last().Text("prompt"));
        f.Configure();
        f.Queue(Clean, f.Repair(), Accept, Clean);
        await f.Run();
        f.Drained();
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
    }

    [Fact]
    public async Task FailedGatePreservesWorkAndRequiresNewReviewBeforeAcceptance()
    {
        using var f = new Fixture();
        f.Configure(max: 1);
        f.Queue(Finding, Advice, f.Repair(), Accept);
        File.WriteAllText(f.Profile, File.ReadAllText(f.Profile).Replace("Arguments=[\"gate\",", "Arguments=[\"fail\","));
        var run = await f.Run(4);
        var state = Runs.Read(run.Text("StatePath"));
        Assert.Equal("Fixture gate", state["LastCommand"].Text("Name"));
        Assert.Equal(7, state["LastCommand"]!.Number("ExitCode"));
        Assert.Equal("review_round_requested", state.Text("Stage"));
        Assert.Equal("open", state["ArchitectWork"]!.Rows("Orders").Single().Text("status"));
        Assert.Equal("open", state["Ledger"]!.Rows("Findings").Single().Text("Status"));
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        f.Configure();
        f.Queue(Clean, Accept, Clean);
        await f.Run();
        f.Drained();
        Assert.Single(File.ReadAllLines(f.Test));
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        Assert.Equal(2, f.Calls.Count(c => c.Text("schemaPath").Contains("assessment")));
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
    }

    [Fact]
    public async Task EarlierCompletionIsReusableOnlyWithUnchangedContext()
    {
        using var f = new Fixture();
        f.Queue(Clean);
        var initial = await f.Run(0, "--task-context", "only this goal", "--reviewer-instructions", "CLI evidence");
        var path = initial.Text("StatePath");
        Assert.Equal(path, (await f.Run(0, "--reviewer-instructions", "CLI evidence")).Text("StatePath"));
        Assert.Equal(3, f.Calls.Length);
        f.Queue(Clean);
        var resumed = await f.Run(0, "--task-context", "", "--reviewer-instructions", "");
        Assert.Equal(path, resumed.Text("StatePath"));
        Assert.Equal(2, resumed.Number("ReviewCycles"));
        Assert.Equal(2, f.Calls.Count(c => c.Text("phase") == "orientation"));
        var reviews = f.Calls.Where(c => c.Text("callKind") == "review").Select(c => string.Join("", c.Strings("arguments"))).ToArray();
        Assert.Contains("CLI evidence", reviews[0]);
        Assert.Contains("only this goal", reviews[0]);
        Assert.DoesNotContain("CLI evidence", reviews[1]);
        Assert.DoesNotContain("fixture-guidance", reviews[1]);
        Assert.DoesNotContain("only this goal", reviews[1]);
        f.Drained();
    }

    [Fact]
    public async Task PreparedWorkReassessesWhenTaskChanges()
    {
        using var f = new Fixture();
        f.Configure(auto: false);
        f.Queue(Finding, Advice, f.Repair(), Accept);
        var path = (await f.Run(2)).Text("StatePath");
        var tree = f.Git("write-tree");
        Assert.Equal(tree, Runs.Read(path)["PendingCommit"].Text("Tree"));
        f.Configure();
        f.Queue(Accept, Clean);
        await f.Run(0, "--task-context", "Check the other consumer.");
        Assert.Equal(tree, f.Git("rev-parse", "HEAD^{tree}"));
        Assert.Equal(2, f.Calls.Count(c => c.Text("schemaPath").Contains("assessment")));
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        Assert.Equal("accepted", Runs.Read(path)["ArchitectWork"]!.Rows("Orders").Single().Text("status"));
        f.Drained();
    }

    [Fact]
    public async Task InvalidArchitectureDecisionsRetryWithoutPartiallyMerging()
    {
        using var f = new Fixture();
        var invalid = Plan(Accept);
        invalid["workOutcomes"] = new JsonArray();
        var unknown = Plan(Advice);
        unknown["selectedWorkIds"] = Node(new[] { "unknown" });
        f.Queue(Finding, new { result = unknown.ToJsonString() }, Advice, f.Repair(), new { result = invalid.ToJsonString() }, Accept, Clean);
        var path = (await f.Run()).Text("StatePath");
        var state = Runs.Read(path);
        Assert.Equal(2, state.Rows("RoleCalls").Count(c => c.Array("Attempts").Count == 2));
        Assert.Single(state["ArchitectWork"]!.Rows("Orders"));
        Assert.Equal("accepted", state["ArchitectWork"]!.Rows("Orders").Single().Text("status"));
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        f.Drained();
    }

    [Fact]
    public async Task TechnicalClassifierFailureRetriesOnlyTheAmbiguousText()
    {
        using var f = new Fixture();
        const string text = "The change appears consistent with some surrounding code.";
        var bad = new { result = "{}", exitCode = 1, stderr = "not logged in" };
        f.Queue(new { result = text }, bad);
        var path = (await f.Run(2)).Text("StatePath");
        Assert.Equal("classifying", Runs.Read(path).Text("Stage"));
        f.Queue(new { result = """{"schemaVersion":"1.0","hasFindings":true}""" }, Advice, f.Repair(), Accept, Clean);
        await f.Run();
        f.Drained();
        Assert.Equal(2, f.Calls.Count(c => c.Text("schemaPath").Contains("review-classification")));
        Assert.Equal(2, f.Calls.Count(c => c.Text("callKind") == "review"));
        Assert.Contains(text, f.Calls.Single(c => c.Text("schemaPath").Contains("fixer-result")).Text("prompt"));
    }

    [Fact]
    public async Task PolicyChangesDuringTestingAndEvidenceDuringGatesRequireCurrentAssessment()
    {
        using var f = new Fixture();
        f.Configure(wait: true);
        f.Queue(Finding, Advice, f.Repair(), Accept, Accept, Clean);
        var running = f.Cli(0, [.. f.Options, "--json"]);
        try
        {
            await Wait(f.Gate, running);
            var id = JsonNode.Parse(await f.Cli(0, "list"))!.AsArray().Single().Text("id");
            await f.Cli(0, "reassess", id, "Gate found new evidence");
            f.Configure();
        }
        finally
        {
            File.WriteAllText(f.Signal, "ok");
            await running;
        }
        f.Drained();
        Assert.Equal(2, File.ReadAllLines(f.Gate).Length);
        Assert.Single(File.ReadAllLines(f.Test));
        Assert.Single(f.Calls, c => c.Text("prompt").Contains("Gate found new evidence"));
        Assert.Equal(2, f.Calls.Count(c => c.Text("schemaPath").Contains("assessment")));
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
    }
}
