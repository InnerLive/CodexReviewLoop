using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public class RestartTests
{
    [Fact]
    public async Task ManualCommitRequalifiesWithCurrentGatesExactlyOnce()
    {
        using var f = new Fixture();
        f.Configure(auto: false);
        f.Queue(Finding, Advice, f.Repair(), Accept);
        var path = (await f.Run(2)).Text("StatePath");
        var pending = Runs.Read(path)["PendingCommit"]!;
        f.Git("commit", "-qm", pending.Text("Message"));
        var actual = f.Git("rev-parse", "HEAD");
        f.Configure();
        File.WriteAllText(f.Profile, File.ReadAllText(f.Profile).Replace("Fixture gate", "New gate"));
        f.Queue(Clean);
        await f.Run();
        Assert.Equal(actual, f.Git("rev-parse", "HEAD"));
        Assert.Null(Runs.Read(path)["PendingCommit"]);
        Assert.Single(Runs.Read(path).Array("LoopCommits"));
        Assert.Equal(2, File.ReadAllLines(f.Gate).Length);
        f.Drained();
    }

    [Fact]
    public async Task InterruptedCompletionOnlyRepeatsTheAssessment()
    {
        using var f = new Fixture();
        f.Queue(Clean, new { phase = "completion", exitCode = 1, stderr = "not logged in" });
        var first = await f.Run(2);
        Assert.Equal(1, first.Number("CleanPasses"));
        Assert.Equal(first.Text("StatePath"), (await f.Run()).Text("StatePath"));
        Assert.Single(f.Calls, c => c.Text("callKind") == "review");
        Assert.Equal(2, f.Calls.Count(c => c.Text("phase") == "completion"));
        f.Drained();
    }

    [Fact]
    public async Task AnalysisMutationCannotAuthorizeCommit()
    {
        using var f = new Fixture();
        var assessment = Node(Accept);
        assessment["mutations"] = Node(new[] { new { path = "added.txt", content = "foreign" } });
        f.Queue(Finding, Advice, f.Repair(), assessment);
        var failed = await f.Run(2);
        Assert.Equal("failed", failed.Text("Status"));
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        Assert.False(File.Exists(f.Gate));
        Assert.Equal("open", Runs.Read(failed.Text("StatePath"))["ArchitectWork"]!.Rows("Orders").Single().Text("status"));
        f.Drained();
    }

    [Fact]
    public async Task RetryNativeReviewWithNewGuidanceAndAutomaticBase()
    {
        using var f = new Fixture();
        f.Git("branch", "topic", f.Head);
        f.Git("switch", "-q", "topic");
        f.Git("commit", "--allow-empty", "-qm", "topic");
        f.Git("switch", "-qc", "child");
        f.Queue(new { result = "Reviewer failed to output a response." });
        var first = await f.Run(2, "--review-base", "Auto");
        Assert.Equal("topic", Runs.Read(first.Text("StatePath")).Text("ReviewBase"));
        f.Queue(Clean);
        var second = await f.Run(0, "--reviewer-instructions", "Check the topic.");
        Assert.Equal(first.Text("StatePath"), second.Text("StatePath"));
        var reviews = f.Calls.Where(c => c.Text("callKind") == "review").ToArray();
        Assert.Equal(2, reviews.Length);
        Assert.Contains("Check the topic.", string.Join(" ", reviews[1].Strings("arguments")));
        Assert.Equal(new[] { "review", "--base", "topic" }, reviews[1].Strings("arguments")[^3..]);
        f.Drained();
    }

    [Fact]
    public async Task BranchLedgersAreIndependentAndBaseMovementStopsResume()
    {
        using var f = new Fixture();
        f.Configure(max: 1, passes: 2);
        f.Queue(Clean, Clean);
        var first = await f.Run(4);
        f.Git("switch", "-qc", "other");
        var other = await f.Run(4);
        Assert.NotEqual(first.Text("LedgerPath"), other.Text("LedgerPath"));
        f.Git("switch", "-q", "main");
        f.Git("commit", "--allow-empty", "-qm", "new base");
        f.Git("switch", "-q", "feature");
        var saved = File.ReadAllText(first.Text("StatePath"));
        Assert.Contains("base", (await f.Run(2)).Text("Reason"));
        Assert.Equal(saved, File.ReadAllText(first.Text("StatePath")));
        f.Drained();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FixerRecoversPartialEditsOrResumesRejectedWork(bool partial)
    {
        using var f = new Fixture();
        f.Configure(attempts: partial ? 1 : 2);
        var broken = new { result = "partial", emitThread = false, mutations = new[] { new { path = "partial.txt", content = "kept" } } };
        if (partial) f.Queue(Finding, Advice, broken, f.Repair(), Accept, Clean);
        else f.Queue(Finding, Advice, f.Repair(), Reject, f.Repair(text: "corrected"), Accept, Clean);
        await f.Run();
        f.Drained();
        var fixes = f.Calls.Where(c => c.Text("schemaPath").Contains("fixer-result")).ToArray();
        Assert.Equal(2, fixes.Length);
        Assert.Equal(partial ? "exec" : "resume", fixes[1].Text("callKind"));
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
        if (partial) Assert.Equal("kept", f.Git("show", "HEAD:partial.txt"));
        else Assert.Equal("corrected", f.Git("show", "HEAD:README.txt"));
    }

    [Fact]
    public async Task RetainedPatchCanBeRequalifiedWithoutTrustingStaleReview()
    {
        using var f = new Fixture();
        f.Configure(max: 1);
        f.Queue(Finding, Advice, f.Repair(), Reject);
        var first = await f.Run(4);
        Assert.NotNull(Runs.Read(first.Text("StatePath"))["RetainedCandidate"]);
        f.Configure();
        f.Queue(Clean, Accept, Clean);
        await f.Run(0, "--reviewer-instructions", "Validate export again.");
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
        Assert.Equal("fixed", f.Git("show", "HEAD:README.txt"));
        Assert.Equal(3, f.Calls.Count(c => c.Text("callKind") == "review"));
        f.Drained();
    }
}
