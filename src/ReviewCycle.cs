using System;

namespace ReviewLoop
{
    public enum NextStep { Review, RequiredFix, ProcessWork, AssessCompletion, LimitReached }
    public enum PauseDecision { Wait, Halt, Missed }

    // Only the driver executes actions. These decisions have no I/O, so a
    // resumed run and an uninterrupted run evaluate exactly the same rules.
    public sealed class ReviewCycle
    {
        public string Stage { get; set; } = "";
        public int Used { get; set; }
        public int Budget { get; set; }
        public bool Clean { get; set; }
        public bool LessonsFinal { get; set; }
        public bool NeedsReview { get; set; }
        public bool HasWork { get; set; }
        public bool RequiredFix { get; set; }
        public NextStep Next()
        {
            if (RequiredFix && Stage != "review_round_requested" && !HasWork)
                return Used < Budget ? NextStep.RequiredFix : NextStep.LimitReached;

            if (Clean || LessonsFinal || (!NeedsReview && IsRetrospective(Stage)))
                return HasWork ? NextStep.ProcessWork : NextStep.AssessCompletion;

            // Resuming an interrupted review does not start a new review.
            return Used >= Budget && Stage != "reviewing" ? NextStep.LimitReached : NextStep.Review;
        }

        public static bool IsRetrospective(string stage) =>
            stage == "lessons_learned_analyzing" || stage == "lessons_learned_completed";

        public static bool IsBoundary(string stage) =>
            stage == "initialized" || stage == "clean_review" || stage == "fix_committed"
            || stage == "review_round_requested" || stage == "limit_reached";

        public static bool NeedsCritique(int start, int count, int covered, int requests) =>
            requests > 0 || (start > 0 && count >= start && count > covered);

        public static bool CleanGate(int passes, int required, string cleanHead, string head) =>
            passes >= required && String.Equals(cleanHead, head, StringComparison.OrdinalIgnoreCase);

        public static string LessonsEvidence(bool requalify, string status, string head, string trigger,
                                             string completed, bool reviewAfterCommit)
        {
            if (requalify || status != "completed" || String.IsNullOrWhiteSpace(completed)
                || !String.Equals(head, completed, StringComparison.OrdinalIgnoreCase)) return "";
            if (String.Equals(trigger, completed, StringComparison.OrdinalIgnoreCase))
                return "retrospective accepted without a commit";
            return reviewAfterCommit ? "" : "final retrospective guidance change verified";
        }

        public static PauseDecision Pause(string requested, string at, string boundary,
            string targetStage, bool roundBoundary, bool commitPending, int cycle, int requestedCycle)
        {
            if (requested == "BeforeCommit" && (boundary == "commit" || at == "BeforeCompletion" || commitPending)
                || requested == "AfterRound" && cycle > requestedCycle)
                return PauseDecision.Missed;

            if (requested == "AfterRole" || requested == at ||
                requested == "AfterRound" && (roundBoundary || IsRetrospective(targetStage) || at == "BeforeCompletion"))
                return PauseDecision.Halt;
            return PauseDecision.Wait;
        }
    }
}
