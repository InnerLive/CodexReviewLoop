using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public class WorkflowTests
{
    // Observable results from 5246aaa. Compare at every invocation, including
    // partial work, the index, role routing and the exact message emitted by Git.
    [Theory]
    [InlineData("clean", "completed:0:2:2")]
    [InlineData("failure", "failed:2:1:0,completed:0:1:1")]
    [InlineData("ambiguous", "completed:0:1:1")]
    [InlineData("repair", "completed:0:2:1")]
    [InlineData("retained", "limit_reached:4:1:0,limit_reached:4:2:0,completed:0:3:1")]
    public async Task Reference(string scenario, string expected)
    {
        using var f = new Fixture();
        f.Configure(passes: scenario == "clean" ? 2 : 1, max: scenario == "retained" ? 1 : 4);
        if (scenario == "ambiguous")
            File.AppendAllText(f.Profile, "\n[RoleOverrides.ReviewClassifier]\nModel='gpt-6.1-sol'\nThinking='low'\n");
        var bad = new { result = "Reviewer failed to output a response." };
        var ambiguous = new { result = "The patch appears internally consistent with its surrounding implementation." };
        var classify = new { result = """{"schemaVersion":"1.0","hasFindings":false}""" };
        f.Queue(scenario switch
        {
            "clean" => [Clean, Clean],
            "failure" => [bad, Clean],
            "ambiguous" => [ambiguous, classify],
            "repair" => [Finding, Advice, f.Repair(), Accept, Clean],
            _ => [Finding, Advice, f.Repair(), Reject, Clean, Accept, Clean]
        });
        string? root = null;
        foreach (var step in expected.Split(','))
        {
            var code = int.Parse(step.Split(':')[1]);
            var result = await f.Run(code, "--model-tier", "Balanced");
            root ??= result.Text("RunRoot");
            Assert.Equal(root, result.Text("RunRoot"));
            Assert.Equal(step, $"{result["Status"]}:{result["ExitCode"]}:{result["ReviewCycles"]}:{result["CleanPasses"]}");
            Assert.Equal("feature", f.Git("branch", "--show-current"));
            Assert.Empty(f.Git("diff", "--cached", "--name-only"));
            bool dirty = step == "limit_reached:4:1:0";
            Assert.Equal(dirty ? " M README.txt\n?? added.txt" : "", f.Git("status", "--porcelain").ReplaceLineEndings("\n"));
            var state = Runs.Read(result.Text("StatePath"));
            Assert.Equal(dirty, state["RetainedCandidate"] != null);
            if (code == 2) Assert.Contains("technical failure", result.Text("Reason"));
            if (dirty)
            {
                Assert.Equal("fixed", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
                Assert.Equal("retained", File.ReadAllText(Path.Join(f.Repo, "added.txt")));
                Assert.False(File.Exists(f.Gate));
                Assert.Equal("open", state["ArchitectWork"]!.Rows("Orders").Single().Text("status"));
            }
            if (code == 0) Assert.NotNull(state["ArchitectWork"]!["OverallAssessment"]);
        }
        f.Drained();
        Assert.Single(File.ReadAllLines(f.Gate));
        var repaired = scenario is "repair" or "retained";
        Assert.Equal(repaired ? "1" : "0", f.Git("rev-list", "--count", f.Head + "..HEAD"));
        Assert.Equal(f.Git("rev-parse", "HEAD^{tree}"), f.Git("write-tree"));
        var calls = f.Calls;
        var kinds = string.Join(",", calls.Select(c => c.Text("callKind")));
        Assert.Equal(scenario switch
        {
            "ambiguous" => "exec,review,exec,resume",
            "repair" => "exec,review,resume,exec,resume,review",
            "retained" => "exec,review,resume,exec,resume,review,resume,review",
            _ => "exec,review,review,resume"
        }, kinds);
        foreach (var call in calls)
        {
            var argv = call.Strings("arguments");
            Assert.Contains("--yolo", argv);
            Assert.Contains("-C", argv);
            Assert.Contains("service_tier='default'", argv);
            if (call.Text("callKind") == "review")
            {
                Assert.Equal(new[] { "review", "--base", "main" }, argv[^3..]);
                Assert.Empty(call.Text("prompt"));
                Assert.DoesNotContain("--json", argv);
                Assert.Contains("fixture-guidance", string.Join("", argv));
                Assert.Empty(call.Text("schemaPath"));
            }
            else
            {
                Assert.Contains("--ignore-user-config", argv);
                Assert.Contains("--ignore-rules", argv);
                Assert.Contains("--json", argv);
                Assert.EndsWith(".schema.json", call.Text("schemaPath"));
                Assert.NotEmpty(call.Text("resultPath"));
            }
        }
        if (scenario == "ambiguous")
        {
            Assert.EndsWith("review-classification-v1.schema.json", calls[2].Text("schemaPath"));
            Assert.Contains("gpt-6.1-sol", calls[2].Strings("arguments"));
            Assert.Contains(ambiguous.result, calls[2].Text("prompt"));
            Assert.DoesNotContain("Meet the repository contract.", calls[2].Text("prompt"));
        }
        if (!repaired) { Assert.Equal(f.Head, f.Git("rev-parse", "HEAD")); return; }
        Assert.Single(File.ReadAllLines(f.Test));
        Assert.Contains("fixture-defect", calls[2].Text("prompt"));
        Assert.Contains("fixture-approach", calls[3].Text("prompt"));
        Assert.Contains("fixture-fix", calls[4].Text("prompt"));
        Assert.Contains("W-1", calls[3].Text("prompt"));
        Assert.Equal("fixed", f.Git("show", "HEAD:README.txt"));
        Assert.Equal("retained", f.Git("show", "HEAD:added.txt"));
        Assert.Equal("Fix: Repair export\n\nRestore consumer contract\n\nChanges:\n- Align both files\n\nVerified:\n- Targeted regression test\n- Fixture gate",
            f.Git("show", "-s", "--format=%B").ReplaceLineEndings("\n"));
    }

    [Fact]
    public async Task CheckpointPinsModelsSpeedBaseAndIdentity()
    {
        using var f = new Fixture();
        f.Configure(passes: 3, max: 1);
        f.Variables["CODEX_REVIEW_LOOP_FAKE_PLAN"] = "pro";
        f.Queue(Clean, Clean, Clean);
        var first = await f.Run(4, "--review-base", f.Head, "--speed", "fast", "--task-context", "original");
        var path = first.Text("StatePath");
        var before = File.ReadAllText(path);
        await f.Run(2, "--review-base", "main");
        await f.Run(2, "--model-tier", "Economy");
        Assert.Equal(before, File.ReadAllText(path));
        f.Variables["CODEX_REVIEW_LOOP_FAKE_PLAN"] = "plus";
        var second = await f.Run(4);
        Assert.Equal(path, second.Text("StatePath"));
        var state = Runs.Read(path);
        Assert.Equal("Balanced", state["ModelSettings"].Text("Tier"));
        Assert.Equal("original", state.Text("TaskContext"));
        Assert.Equal("fast", state.Text("Speed"));
        Assert.Equal(1, state.Number("ReviewCyclesThisInvocation"));
        Assert.Equal(f.Head, state.Text("ReviewBase"));
        await f.Run(0, "--speed", "standard");
        Assert.Equal("standard", Runs.Read(path).Text("Speed"));
        Assert.All(f.Calls.Take(3), c => Assert.Contains("fast_mode", c.Strings("arguments")));
        Assert.DoesNotContain("fast_mode", f.Calls.Last().Strings("arguments"));
        f.Drained();
    }

    [Fact]
    public async Task StartupValidationBeforeModelCalls()
    {
        using var f = new Fixture();
        f.Queue();
        await f.Run(2, "--review-base", "no-such-ref");
        f.Variables["CODEX_REVIEW_LOOP_FAKE_MODELS"] = "missing";
        var unavailable = await f.Run(2);
        Assert.Contains("unavailable", unavailable.Text("Reason"));
        Assert.False(Directory.Exists(f.FileAt("logs")));
        f.Variables.Clear();
        f.Configure(gate: f.FileAt("missing"));
        var failed = await f.Run(2);
        Assert.Contains("Fixture gate", failed.Text("Reason"));
        Assert.False(File.Exists(f.Log));
    }
}
