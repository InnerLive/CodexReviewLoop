using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public class BoundaryTests
{
    static JsonObject Hold(Fixture f, object item)
    {
        var signal = Node(item).AsObject();
        signal["signalPath"] = f.FileAt("active");
        signal["waitForPath"] = f.Signal;
        return signal;
    }

    static async Task<JsonObject> During(Fixture f, string marker, string at, int exit = 5, string action = "pause", string target = "")
    {
        var running = f.Cli(exit, [.. f.Options, "--json"]);
        try
        {
            await Wait(marker, running);
            string id = Assert.Single(JsonNode.Parse(await f.Cli(0, "list"))!.AsArray()).Text("id");
            if (action == "pause") await f.Cli(0, "pause", id, at, "Inspect phase", "--agent");
            else if (action == "reassess") await f.Cli(0, "reassess", id, "New fact");
            else await f.Cli(0, "message", id, target, "New fact", "--required");
        }
        finally
        {
            File.WriteAllText(f.Signal, "continue");
            await running;
        }
        return Runs.Read(JsonNode.Parse(await running).Text("StatePath")).AsObject();
    }

    [Theory]
    [InlineData("review", "AfterRole", "classifying")]
    [InlineData("classifier", "AfterRole", "clean_review")]
    [InlineData("fix", "AfterRole", "testing")]
    [InlineData("fix", "AfterRound", "fix_committed")]
    [InlineData("test", "AfterRole", "tested")]
    [InlineData("assess", "BeforeCommit", "verified")]
    [InlineData("assess", "AfterRole", "verified")]
    [InlineData("reject", "AfterRound", "review_round_requested")]
    [InlineData("gate", "BeforeCommit", "committing")]
    [InlineData("completion", "BeforeCompletion", "completing")]
    [InlineData("critic", "AfterRole", "clean_review")]
    [InlineData("lessons", "AfterRound", "lessons_learned_completed")]
    public async Task SafeHaltDoesNotRepeatCompletedWork(string phase, string at, string stage)
    {
        using var f = new Fixture(agents: phase == "lessons");
        var marker = f.FileAt("active");
        object At(string name, object plan) => phase == name ? Hold(f, plan) : plan;
        f.Configure(max: phase == "reject" ? 1 : 4, passes: phase == "critic" ? 2 : 1, critic: phase == "critic" ? 1 : 0,
            lessons: phase == "lessons" ? 1 : 0, wait: phase == "gate");
        if (phase is "review" or "classifier")
            f.Queue(At("review", new { result = "The patch appears internally consistent with its surrounding implementation." }),
                At("classifier", new { result = """{"schemaVersion":"1.0","hasFindings":false}""" }));
        else if (phase == "completion")
            f.Queue(Clean, Hold(f, new { phase = "completion" }));
        else if (phase == "critic") f.Queue(Clean, Hold(f, new { }), Clean);
        else
        {
            List<object> steps = [Finding, Advice, At("fix", f.Repair(phase == "test"))];
            if (phase == "reject") steps.AddRange([Hold(f, Reject), Clean]);
            steps.Add(At("assess", Accept));
            steps.Add(Clean);
            if (phase == "lessons") steps.Add(Hold(f, new { result = """{"schemaVersion":"2.0","summary":"Enough guidance","diagnosis":{"summary":"none","causes":[],"guidanceAssessment":[]},"changes":[]}""" }));
            if (phase == "test") marker = f.Test;
            if (phase == "gate") marker = f.Gate;
            f.Queue(steps.ToArray());
        }
        var state = await During(f, marker, at);
        Assert.Equal("paused", state.Text("Status"));
        Assert.Equal(stage, state.Text("Stage"));
        var pause = state["Operator"]!.Object("Pause");
        var id = Runs.Id(Path.Join(state.Text("RunRoot"), "run-v1.json"));
        var status = JsonNode.Parse(await f.Cli(0, "status", id))!;
        Assert.Equal("free", status["Observed"].Text("RepositoryLease"));
        Assert.Empty(pause.Text("UserPauseId"));
        if (stage is "verified" or "testing" or "tested" or "review_round_requested")
        {
            Assert.Equal(2, state["Expected"]!.Array("Paths").Count);
            Assert.NotNull(pause["Backup"]);
            Assert.False(File.Exists(f.Gate));
            Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        }
        if (stage == "testing")
        {
            var manifest = pause["Backup"].Text("Manifest");
            var bytes = File.ReadAllBytes(manifest);
            File.AppendAllText(manifest, "bad");
            await f.Cli(2, "resume", id);
            File.WriteAllBytes(manifest, bytes);
            Assert.False(File.Exists(f.Test));
        }
        if (phase == "reject")
        {
            Assert.NotNull(state["RetainedCandidate"]);
            f.Configure();
        }
        if (phase == "review") Assert.DoesNotContain(f.Calls, c => c.Text("schemaPath").Contains("classification"));
        if (phase == "gate")
        {
            Assert.True(Assert.Single(state["Operator"]!.Rows("Requests")).Flag("Missed"));
            Assert.NotNull(state["PendingCommit"]);
        }
        await f.Cli(0, "resume", id);
        f.Drained();
        Assert.Single(File.ReadAllLines(f.Gate));
        Assert.Empty(f.Git("status", "--porcelain"));
        Assert.Single(f.Calls, c => c.Text("phase") == "orientation");
        if (File.Exists(f.Test))
        {
            Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("fixer-result"));
            Assert.Single(File.ReadAllLines(f.Test));
            Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
        }
    }

    [Fact]
    public async Task TechnicalFailureCannotBeTurnedIntoPause()
    {
        using var f = new Fixture();
        f.Queue(Hold(f, new { result = "Reviewer failed to output a response." }));
        var failed = await During(f, f.FileAt("active"), "AfterRole", 2);
        Assert.Equal("failed", failed.Text("Status"));
        var id = Runs.Id(Path.Join(failed.Text("RunRoot"), "run-v1.json"));
        var status = JsonNode.Parse(await f.Cli(0, "status", id))!;
        var published = Assert.Single(status.Rows("Requests"));
        Assert.Equal("published", published.Text("Status"));
        Assert.Null(failed["Operator"]!["Pause"]);
        Assert.False(failed.Rows("RoleCalls").Last().Flag("Success"));
        var stopped = await f.Run(5);
        var recovered = Runs.Read(stopped.Text("StatePath"));
        var saved = Assert.Single(recovered["Operator"]!.Rows("Requests"));
        Assert.Equal(published.Text("Id"), saved.Text("Id"));
        Assert.Equal("reached", saved.Text("Status"));
        Assert.Single(f.Calls, c => c.Text("callKind") == "review");
    }

    [Fact]
    public async Task MutatingGatePreservesEvidenceAndThePauseRemainsPending()
    {
        using var f = new Fixture();
        f.Configure(wait: true);
        f.Queue(Finding, Advice, f.Repair(), Accept);
        var worker = f.Cli(2, [.. f.Options, "--json"]);
        string id = "";
        var unexpected = Path.Join(f.Repo, "unexpected.log");
        try
        {
            await Wait(f.Gate, worker);
            id = Assert.Single(JsonNode.Parse(await f.Cli(0, "list"))!.AsArray()).Text("id");
            await f.Cli(0, "pause", id, "AfterRole", "Inspect phase", "--agent");
            File.WriteAllText(unexpected, "preserve");
        }
        finally
        {
            File.WriteAllText(f.Signal, "continue");
            await worker;
        }
        var state = Runs.Read(JsonNode.Parse(await worker).Text("StatePath"));
        Assert.Equal("failed", state.Text("Status"));
        Assert.NotNull(state["ActiveHostGateRecovery"]!["Observed"]);
        Assert.Equal("preserve", File.ReadAllText(unexpected));
        var pending = JsonNode.Parse(await f.Cli(0, "status", id))!;
        Assert.Equal("pause", Assert.Single(pending.Rows("Requests")).Text("Kind"));
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
    }

    [Fact]
    public async Task MandatoryFixAtExhaustedCleanBudgetDefersUntilResume()
    {
        using var f = new Fixture();
        f.Configure(max: 1);
        f.Queue(Hold(f, Clean));
        var limited = await During(f, f.FileAt("active"), "", 4, "message", "Fixer");
        Assert.Equal("limit_reached", limited.Text("Status"));
        Assert.Equal("pending", limited["Operator"]!.Rows("Requests").Single().Rows("Deliveries").Single().Text("Status"));
        f.Queue(f.Repair(), new { result = """{"schemaVersion":"2.0","accept":true,"summary":"Repaired","feedback":[],"commitMessage":{"subject":"Adjust","rationale":"Contract","changes":[]},"newOrders":[],"workOutcomes":[],"goalComplete":true}""" }, Clean);
        await f.Run();
        f.Drained();
        Assert.Single(f.Calls, c => c.Text("prompt").Contains("New fact"));
    }

    [Fact]
    public async Task ReassessmentDuringAcceptanceReplacesOnlyTheDecision()
    {
        using var f = new Fixture();
        f.Queue(Finding, Advice, f.Repair(), Hold(f, Accept), Accept, Clean);
        var state = await During(f, f.FileAt("active"), "", 0, "reassess");
        Assert.Equal("completed", state.Text("Status"));
        Assert.Equal(2, f.Calls.Count(c => c.Text("schemaPath").Contains("assessment")));
        Assert.Single(f.Calls, c => c.Text("prompt").Contains("New fact"));
        Assert.Single(File.ReadAllLines(f.Test));
        Assert.Single(File.ReadAllLines(f.Gate));
        f.Drained();
    }
}
