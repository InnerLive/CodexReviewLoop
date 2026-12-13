using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public class StateTests
{
    [Fact]
    public void IsoOrderIgnoresLocalCalendar()
    {
        var previous = System.Globalization.CultureInfo.CurrentCulture;
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = new System.Globalization.CultureInfo("ar-SA");
            Assert.True(ReadStamp("2026-01-02T00:01:00+02:00") < ReadStamp("2026-01-01T23:59:00Z"));
            Assert.Equal(2026, ReadStamp("2026-01-01T00:00:00.1234567+00:00").Year);
        }
        finally { System.Globalization.CultureInfo.CurrentCulture = previous; }
    }

    [Theory]
    [InlineData("resolved", 1)]
    [InlineData("duplicate", 0)]
    [InlineData("superseded", 0)]
    [InlineData("open", 0)]
    [InlineData("blocked", 0)]
    public void RecurrenceAlwaysReopensTheFinding(string status, int verified)
    {
        using var f = new Fixture();
        var path = f.FileAt("ledger.json");
        Assert.Throws<InvalidDataException>(() => FindingLedger.Load(path));
        var ledger = FindingLedger.Load(path, f.Repo);
        Assert.Equal("2.0", ledger.Text("SchemaVersion"));
        Assert.Empty(ledger.Array("Findings"));
        string Add(string review) => FindingLedger.Add(ledger, "title", "description", "review", "run", 1, "head", review, ["one", "two"]);
        var id = Add("r1");
        var first = Assert.Single(ledger.Rows("Findings"));
        first["Status"] = status;
        if (status == "resolved")
        {
            Assert.Throws<InvalidDataException>(() => FindingLedger.Validate(ledger));
            first["Verification"] = Node(new { verdict = "resolved" });
        }
        Assert.Equal(id, Add("r2"));
        FindingLedger.Validate(ledger);
        Write(path, ledger);
        var record = Assert.Single(FindingLedger.Load(path, f.Repo).Rows("Findings"));
        Assert.Equal("open", record.Text("Status"));
        Assert.Equal(1, record.Number("RecurrenceCount"));
        Assert.Equal(verified, record.Number("VerifiedRecurrenceCount"));
        Assert.Equal("r2", record.Text("LastSeenReview"));
        Assert.Equal(2, record.Array("IdentityHistory").Count);
        Assert.Equal(new[] { "one", "two" }, record.Strings("FixPaths"));
        Assert.Null(record["Verification"]);
        Assert.Throws<InvalidDataException>(() => FindingLedger.Load(path, f.Home));
    }

    [Fact]
    public void StableFindingKeyAndReadOnlyHistoryUpgrade()
    {
        var key = FindingLedger.Id(@"src\A.cs", "Cache", "Missing", "Fresh");
        Assert.Equal(key, FindingLedger.Id("src/A.cs", "cache", "missing", "fresh"));
        Assert.NotEqual(key, FindingLedger.Id("src/A.cs", "cache", "wrong", "fresh"));
        Assert.NotEqual(key, FindingLedger.Id("src/A.cs", "cache", "missing", "stale"));
        using var f = new Fixture();
        var path = f.FileAt("ledger.json");
        Write(path, Node(new { SchemaVersion = "1.0", RepoPath = f.Repo, Findings = new[] { new { Id = key, Title = "Old", Status = "open" } } }));
        var migrated = FindingLedger.Load(path, f.Repo);
        Assert.Equal("2.0", migrated.Text("SchemaVersion"));
        Assert.Equal("1.0", Runs.Read(path).Text("SchemaVersion"));
        var entry = Assert.Single(migrated.Rows("Findings"));
        Assert.Single(entry.Array("IdentityHistory"));
        Assert.Empty(entry.Array("Relations"));
        Assert.Equal("", entry.Text("LastBlockedHead"));
    }

    [Fact]
    public void OrderChangesAreAtomicAndOmissionDoesNotCloseWork()
    {
        var initial = Node(new { Revision = 0, Orders = new JsonArray() }).AsObject();
        var advice = JsonNode.Parse(Node(Advice).Text("result"))!.AsObject();
        var work = Engine.Preview(initial, advice, "advice", [], true);
        Assert.Empty(initial.Array("Orders"));
        var original = work.ToJsonString();
        var missing = Node(new { orders = new JsonArray(), selectedWorkIds = new JsonArray() }).AsObject();
        Assert.Equal(original, Engine.Preview(work, missing, "advice", [], false).ToJsonString());
        Assert.Throws<InvalidDataException>(() => Engine.Preview(work, missing, "advice", [], true));
        foreach (string[] ids in new[] { new[] { "w-1" }, new[] { "W-1", "W-1" }, new[] { "unknown" } })
        {
            missing["selectedWorkIds"] = Node(ids);
            Assert.Throws<InvalidDataException>(() => Engine.Preview(work, missing, "advice", [], true));
        }
        var invalid = JsonNode.Parse(Node(Accept).Text("result"))!.AsObject();
        var extra = advice["orders"]![0]!.DeepClone();
        extra["id"] = "W-2";
        invalid.Array("newOrders").Add(extra);
        Assert.Throws<InvalidDataException>(() => Engine.Preview(work, invalid, "assessment", ["W-1"], false));
        invalid["goalComplete"] = false;
        invalid["workOutcomes"]![0]!["evidence"] = " ";
        Assert.Throws<InvalidDataException>(() => Engine.Preview(work, invalid, "assessment", ["W-1"], false));
        invalid["workOutcomes"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => Engine.Preview(work, invalid, "assessment", ["W-1"], false));
        Assert.Equal(original, work.ToJsonString());
        var rejected = JsonNode.Parse(Node(Reject).Text("result"))!.AsObject();
        Assert.Throws<InvalidDataException>(() => Engine.Preview(initial, rejected, "completion", [], false));
        advice.Array("orders").Add(advice["orders"]![0]!.DeepClone());
        advice["goal"] = new JsonObject();
        Assert.Throws<InvalidDataException>(() => Engine.Preview(work, advice, "orientation", [], false));
        Assert.Equal(original, work.ToJsonString());
        work["Orders"]![0]!["status"] = "withdrawn";
        Assert.Throws<InvalidDataException>(() => Engine.Preview(work, advice, "advice", [], true));
    }

    [Fact]
    public void CommitTextUsesOnlyAuthoritativeEvidenceAndBoundsUntrustedLines()
    {
        var proposal = Node(new
        {
            subject = " \n ",
            rationale = "Authorization: Bearer synthetic-key",
            changes = Enumerable.Range(0, 20).Select(n => n + new string('x', 500)).ToArray()
        }).AsObject();
        var fixer = Node(new { summary = "Restore\ncontract", testExecution = new { Passed = false, FilePath = "tool" } }).AsObject();
        var findings = new[] { Node(new { Title = "first" }).AsObject(), Node(new { Title = "second" }).AsObject() };
        var message = Engine.Message("Fix", proposal, fixer, findings, ["gate", "Gate"]);
        Assert.StartsWith("Fix: Restore contract", message);
        Assert.Contains("Findings addressed:\n- first\n- second", message);
        Assert.DoesNotContain("synthetic-key", message);
        Assert.DoesNotContain("Targeted regression test", message);
        Assert.EndsWith("Verified:\n- gate", message);
        Assert.True(message.Length <= 4000);
        Assert.Equal(8, message.Split('\n').Count(l => l.Contains("xxx")));
        Assert.StartsWith("Fix: first", Engine.Message("Fix", proposal, new JsonObject(), findings, []));
    }

    [Fact]
    public async Task MissingWorkOrChangedBindingStopsBeforeAnotherCall()
    {
        using var f = new Fixture();
        f.Configure(max: 1, passes: 2);
        f.Queue(Clean);
        var result = await f.Run(4);
        var path = result.Text("StatePath");
        var saved = Runs.Read(path).AsObject();
        Assert.Equal("feature", saved.Text("Branch"));
        Assert.Equal(f.Head, saved.Text("CurrentHead"));
        Assert.Equal("standard", saved.Text("Speed"));
        Assert.Equal(64, saved.Text("ExecutionFingerprint").Length);
        Assert.True(saved["Ledger"]!.Number("Revision") > 1);
        Assert.True(JsonNode.DeepEquals(saved["Ledger"], Runs.Read(result.Text("LedgerPath"))));
        foreach (var key in new[] { "Format", "ArchitectWork", "ExecutionFingerprint", "ExecutionBinding", "ReviewBaseCommit", "ModelSettings", "Operator" })
        {
            var damaged = saved.DeepClone().AsObject();
            damaged.Remove(key);
            Write(path, damaged);
            var contents = File.ReadAllText(path);
            await f.Run(2);
            Assert.Equal(contents, File.ReadAllText(path));
        }
        Write(path, saved);
        f.Git("commit", "-qm", "intervening", "--allow-empty");
        var failed = await f.Run(2);
        Assert.Contains("HEAD", failed.Text("Reason"));
        Assert.Contains("--new", failed.Text("Reason"));
        Assert.Equal(2, f.Calls.Length);
        f.Drained();
    }

    [Fact]
    public async Task CompletionCanOpenNecessaryWorkAndLaterReorientClosedOrders()
    {
        using var f = new Fixture(agents: true);
        f.Configure(lessons: 1);
        var newOrder = JsonNode.Parse(Node(Reject).Text("result"))!;
        newOrder["newOrders"] = JsonNode.Parse(Node(Advice).Text("result"))!["orders"]!.DeepClone();
        f.Queue(Clean, new { phase = "completion", result = newOrder.ToJsonString() }, Advice, f.Repair(), Accept, Clean,
            new { result = """{"schemaVersion":"2.0","summary":"Enough","diagnosis":{"summary":"fine","causes":[],"guidanceAssessment":[]},"changes":[]}""" });
        var first = await f.Run();
        var path = first.Text("StatePath");
        Assert.Equal("completed", Runs.Read(path)["LessonsLearned"].Text("Status"));
        Assert.Equal(2, first.Number("ReviewCycles"));
        f.Queue(Clean, Advice, f.Repair(mutate: false), Accept);
        var second = await f.Run(0, "--task-context", "Check the other consumer.");
        Assert.Equal(3, second.Number("ReviewCycles"));
        Assert.Equal(path, second.Text("StatePath"));
        var state = Runs.Read(path);
        Assert.Equal("accepted", Assert.Single(state["ArchitectWork"]!.Rows("Orders")).Text("status"));
        Assert.Single(state.Array("LoopCommits"));
        Assert.Equal(2, f.Calls.Count(c => c.Text("phase") == "orientation"));
        Assert.Single(f.Calls, c => c.Text("schemaPath").Contains("lessons-learned"));
        f.Drained();
    }

    [Fact]
    public async Task LiveConfigurationIsReloadedBeforeTheNextDecision()
    {
        using var f = new Fixture();
        f.Configure(max: 1);
        f.Queue(Finding, Advice, f.Repair(true), Accept, Clean, Clean);
        var worker = f.Cli(0, [.. f.Options, "--json"]);
        try
        {
            await Wait(f.Test, worker);
            f.Configure(max: 3, passes: 2);
            File.WriteAllText(f.Profile, File.ReadAllText(f.Profile).Replace("'Fix'", "'Reloaded'") + "\nInactivityTimeoutMinutes=47\n");
        }
        finally
        {
            File.WriteAllText(f.Signal, "continue");
            await worker;
        }
        var result = JsonNode.Parse(await worker)!;
        Assert.Equal(3, result.Number("ReviewCycles"));
        Assert.StartsWith("Reloaded:", f.Git("show", "-s", "--format=%s"));
        string log = File.ReadAllText(Path.Join(result.Text("RunRoot"), "terminal.log"));
        Assert.Contains("Reloaded live profile settings", log);
        Assert.Contains("MaxReviewCycles", log);
        Assert.Contains("InactivityTimeoutMinutes", log);
        f.Drained();
    }
}
