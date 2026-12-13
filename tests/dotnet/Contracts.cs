using System.Text.Json.Nodes;
using Xunit;

[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace ReviewLoop.Tests;

public class Contracts
{
    [Theory]
    [InlineData("  ", "invalid")]
    [InlineData(" Review canceled.\n", "invalid")]
    [InlineData("Review interrupted.", "invalid")]
    [InlineData("Reviewer failed to output a response.", "invalid")]
    [InlineData("No issues.\n- [P2] Validate the new key.", "finding")]
    [InlineData("This should be fixed.", "finding")]
    [InlineData("KEINE PROBLEME gefunden", "clean")]
    [InlineData("I did not identify a discrete actionable correctness issue.", "clean")]
    [InlineData("Possible concern in the new code.", "ambiguous")]
    public void ClassifyReviewerOutput(string text, string expected) =>
        Assert.Equal(expected, NativeReview.Classify(text).Classification);

    [Theory]
    [InlineData("reviewing", 1, false, false, false, NextStep.Review)]
    [InlineData("initialized", 1, false, false, false, NextStep.LimitReached)]
    [InlineData("clean_review", 1, true, true, false, NextStep.ProcessWork)]
    [InlineData("clean_review", 1, true, false, false, NextStep.AssessCompletion)]
    [InlineData("clean_review", 0, true, false, true, NextStep.RequiredFix)]
    [InlineData("clean_review", 1, true, false, true, NextStep.LimitReached)]
    [InlineData("review_round_requested", 0, false, false, true, NextStep.Review)]
    [InlineData("lessons_learned_analyzing", 1, false, true, false, NextStep.ProcessWork)]
    public void RemainingWork(string stage, int used, bool clean, bool work, bool required, NextStep expected)
    {
        var cycle = new ReviewCycle
        {
            Stage = stage,
            Used = used,
            Budget = 1,
            Clean = clean,
            HasWork = work,
            RequiredFix = required
        };
        Assert.Equal(expected, cycle.Next());
    }

    [Theory]
    [InlineData("AfterRole", "Step", "", false, 1, PauseDecision.Halt)]
    [InlineData("AfterRound", "Step", "", false, 1, PauseDecision.Wait)]
    [InlineData("AfterRound", "Step", "", true, 1, PauseDecision.Halt)]
    [InlineData("AfterRound", "Step", "", false, 2, PauseDecision.Missed)]
    [InlineData("BeforeCommit", "Step", "commit", false, 1, PauseDecision.Missed)]
    [InlineData("BeforeCommit", "BeforeCommit", "", false, 1, PauseDecision.Halt)]
    [InlineData("BeforeCompletion", "BeforeCommit", "", false, 1, PauseDecision.Wait)]
    [InlineData("BeforeCompletion", "BeforeCompletion", "", false, 1, PauseDecision.Halt)]
    public void PauseBoundary(string requested, string at, string boundary, bool round, int cycle, PauseDecision expected) =>
        Assert.Equal(expected, ReviewCycle.Pause(requested, at, boundary, "fixing", round, false, cycle, 1));

    [Fact]
    public void CompletionRequiresCurrentEvidence()
    {
        Assert.True(ReviewCycle.CleanGate(2, 2, "a", "a"));
        Assert.False(ReviewCycle.CleanGate(2, 2, "a", "b"));
        Assert.False(ReviewCycle.CleanGate(1, 2, "a", "a"));
        Assert.Empty(ReviewCycle.LessonsEvidence(true, "completed", "b", "b", "b", false));
        Assert.Empty(ReviewCycle.LessonsEvidence(false, "completed", "b", "a", "b", true));
        Assert.NotEmpty(ReviewCycle.LessonsEvidence(false, "completed", "b", "b", "b", true));
        Assert.NotEmpty(ReviewCycle.LessonsEvidence(false, "completed", "b", "a", "b", false));
        Assert.Empty(ReviewCycle.LessonsEvidence(false, "completed", "c", "a", "b", false));
    }

    [Fact]
    public void CriticDoesNotReplayCoveredReviews()
    {
        Assert.False(ReviewCycle.NeedsCritique(0, 7, 0, 0));
        Assert.True(ReviewCycle.NeedsCritique(0, 7, 0, 1));
        Assert.False(ReviewCycle.NeedsCritique(5, 6, 6, 0));
        Assert.True(ReviewCycle.NeedsCritique(5, 7, 6, 0));
    }

    [Theory]
    [InlineData("Authorization: Bearer FICTITIOUS_TEST_VALUE")]
    [InlineData("{\"password\":\"a phrase FICTITIOUS_TEST_VALUE\"}")]
    [InlineData("api_key=FICTITIOUS_TEST_VALUE")]
    [InlineData("Authorization: Basic FICTITIOUS_TEST_VALUE")]
    public void RedactsBeforeDisplay(string message)
    {
        var data = new JsonObject { ["reasoning"] = "private", ["text"] = message };
        Safe.Clean(data);
        Assert.False(data.ContainsKey("reasoning"));
        Assert.DoesNotContain("FICTITIOUS", data.ToJsonString());
    }
}
