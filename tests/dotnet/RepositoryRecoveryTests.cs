using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public sealed class RepositoryRecoveryTests
{
    static JsonObject Proof(string path) => new()
    {
        ["Path"] = path,
        ["Sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
    };

    [Fact]
    public async Task ProviderSafeguardPreservesFailureAndRequiresExplicitRetry()
    {
        using var f = new Fixture();
        var notice = """{"type":"error","message":"This content was flagged for possible cybersecurity risk."}""";
        f.Queue(new { phase = "orientation", exitCode = 1, stderr = "timeout 500", rawEvents = new[] { notice } }, Clean);
        var result = await f.Run(2);
        Assert.Equal("failed", result.Text("Status"));
        var steps = string.Join(" ", result.Strings("NextSteps"));
        Assert.Contains("provider", steps, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("explicit retry", steps, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("same command", steps, StringComparison.OrdinalIgnoreCase);
        var failed = Runs.Read(result.Text("StatePath"));
        Assert.Equal(0, failed.Number("ReviewCycle"));
        Assert.Equal(0, failed.Number("CleanPasses"));
        Assert.Empty(failed.Array("LoopCommits"));
        Assert.Equal("cyber_safeguard", Assert.Single(failed.Rows("RoleCalls")).Text("FailureKind"));
        Assert.Single(f.Calls);
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
    }

    [Fact]
    public async Task ExternalRefFailureStopsOrdinaryResumeAndRequiresFreshEvidenceAfterApproval()
    {
        using var f = new Fixture();
        f.Configure(passes: 2, max: 1);
        f.Queue(Clean);
        var first = await f.Run(4);
        var path = first.Text("StatePath");
        var state = Runs.Read(path).AsObject();
        var id = state.Text("RunId");
        var repo = new Repository(f.Repo);
        var old = Hash("previous build");
        state["ExecutionFingerprint"] = old;
        state["ExecutionBinding"] = Hash(old + "\n" + id);
        state["ActiveRoleCall"] = Node(new
        {
            Role = "Fixer",
            Phase = "fix",
            CallId = "failed-fixer",
            ThreadId = "preserved-thread",
            Model = "gpt-6.1-sol",
            Thinking = "high",
            Before = state["Expected"],
            OperatorMessageIds = new JsonArray()
        });
        state["Stage"] = "strategy_ready";
        state["ActiveFixAttempt"] = 1;
        var finding = FindingLedger.Add(state.Object("Ledger"), "Repair export", "Missing contract", "review",
            id, 1, repo.Head, "review", []);
        state["ActiveFindingIds"] = Node(new[] { finding });
        var advice = JsonNode.Parse(Node(Advice).Text("result"))!.AsObject();
        state["ArchitectWork"] = Engine.Preview(state.Object("ArchitectWork"), advice, "advice", [], false);
        state["ActiveWorkIds"] = Node(new[] { "W-1" });
        Write(path, state);
        File.WriteAllText(Path.Join(f.Repo, "README.txt"), "preserve tracked candidate");
        File.WriteAllText(Path.Join(f.Repo, "new.txt"), "preserve untracked candidate");
        f.Git("tag", "external");
        var candidate = repo.Snapshot();
        var calls = f.Calls.Length;
        var failure = await f.Run(2);
        Assert.Contains("RefsFingerprint", failure.Text("Reason"));
        var failed = Runs.Read(path);
        var binding = failed.Object("RefFailure");
        var proof = Runs.Read(binding.Text("Path"));
        Assert.Equal("failed-fixer", proof.Text("CallId"));
        Assert.Equal("Fixer", failed.Object("ActiveRoleCall").Text("Role"));
        var stateBytes = File.ReadAllBytes(path);
        var ledger = first.Text("LedgerPath");
        var ledgerBytes = File.ReadAllBytes(ledger);
        var refused = await f.Run(2);
        Assert.Contains("Unresolved Fixer ref failure", refused.Text("Reason"));
        Assert.Equal(stateBytes, File.ReadAllBytes(path));
        Assert.Equal(ledgerBytes, File.ReadAllBytes(ledger));
        Assert.Equal(calls, f.Calls.Length);
        repo.AssertUnchanged(candidate);

        var actor = f.FileAt("actor.txt");
        var role = f.FileAt("role.log");
        File.WriteAllText(actor, "external tag creation");
        File.WriteAllText(role, "closed fixer evidence");
        var evidence = Node(new
        {
            SchemaVersion = "1.0",
            OperatorApproved = true,
            RepoPath = repo.Root,
            RunId = id,
            CallId = "failed-fixer",
            ReviewBaseCommit = failed.Text("ReviewBaseCommit"),
            Failure = binding,
            ApprovedRefDelta = proof["RefDelta"],
            Ledger = Proof(ledger),
            ExternalActorEvidence = new[] { Proof(actor) },
            RoleEvidence = new[] { Proof(role) }
        }).AsObject();
        var package = f.FileAt("approval.json");
        Write(package, evidence);
        string[] options = ["--requalify-external-ref-change", package];
        var preview = await f.Run(0, [.. options, "--requalification-dry-run"]);
        Assert.Equal("requalification_ready", preview.Text("Status"));
        Assert.Equal(stateBytes, File.ReadAllBytes(path));
        Assert.True(JsonNode.DeepEquals(candidate, preview["Candidate"]));
        evidence["StateSha256"] = preview.Text("StateSha256");
        evidence["Candidate"] = candidate;
        Write(package, evidence);
        var applied = await f.Run(0, options);
        Assert.Equal("requalified", applied.Text("Status"));
        Assert.False(applied.Flag("QualificationClaim"));
        var acknowledged = Runs.Read(path);
        Assert.Equal("review_round_requested", acknowledged.Text("Stage"));
        Assert.Equal("running", acknowledged.Text("Status"));
        Assert.Null(acknowledged["ActiveRoleCall"]);
        Assert.Null(acknowledged["LastFixerResult"]);
        Assert.NotNull(acknowledged["RetainedCandidate"]);
        Assert.Equal(ledgerBytes, File.ReadAllBytes(ledger));
        var ackBytes = File.ReadAllBytes(path);
        Assert.Equal("already_requalified", (await f.Run(0, options)).Text("Status"));
        Assert.Equal(ackBytes, File.ReadAllBytes(path));
        Assert.Equal(calls, f.Calls.Length);
        Assert.False(File.Exists(f.Gate));
        repo.AssertUnchanged(candidate);

        f.Configure(passes: 2);
        f.Queue(Clean, Advice, f.Repair(mutate: false), Accept, Clean, Clean);
        var completed = await f.Run(0, "--reviewer-instructions", "Recheck the public contract.");
        f.Drained();
        Assert.Equal("completed", completed.Text("Status"));
        Assert.Equal(2, completed.Number("CleanPasses"));
        var current = Runs.Read(path);
        Assert.Equal(id, current.Text("RunId"));
        Assert.Null(current["RetainedCandidate"]);
        Assert.Null(current["RequalifiedCandidate"]);
        Assert.Equal("accepted", Assert.Single(current.Object("ArchitectWork").Rows("Orders")).Text("status"));
        Assert.Equal("failed-fixer", Assert.Single(current.Rows("ExternalRefRequalifications")).Object("FailedCall").Text("CallId"));
        Assert.True(JsonNode.DeepEquals(binding, Proof(binding.Text("Path"))));
        Assert.Single(current.Object("Ledger").Rows("Findings"), item => item.Text("Id") == finding);
        Assert.Equal("review", f.Calls[calls].Text("callKind"));
        Assert.Equal(3, f.Calls.Skip(calls).Count(c => c.Text("callKind") == "review"));
        Assert.Single(File.ReadAllLines(f.Gate));
        Assert.Single(File.ReadAllLines(f.Test));
        Assert.NotEqual(f.Head, repo.Head);
        Assert.True(repo.Clean);
        Assert.Equal("preserve tracked candidate", f.Git("show", "HEAD:README.txt"));
        Assert.Equal("preserve untracked candidate", f.Git("show", "HEAD:new.txt"));
    }
}
