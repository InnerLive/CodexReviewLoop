using System.Text.Json.Nodes;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal sealed partial class Engine
{
    JsonObject Ledger => state.Object("Ledger");
    IEnumerable<JsonObject> Findings => Ledger.Rows("Findings").Where(f => state.Strings("ActiveFindingIds").Contains(f.Text("Id")));
    bool CleanGate => ReviewCycle.CleanGate(state.Number("CleanPasses"), config.CleanPassesRequired, state.Text("CleanHead"), Head);
    JsonObject? Lessons => state["LessonsLearned"] as JsonObject;
    bool LessonsFinal => Lessons != null && ReviewCycle.LessonsEvidence(state.Flag("NeedsReview"), Lessons.Text("Status"),
        Head, Lessons.Text("TriggerHead"), Lessons.Text("CompletedHead"), Lessons.Flag("ReviewAfterCommit")) != "";

    JsonObject Drive()
    {
        while (true)
        {
            stop.Token.ThrowIfCancellationRequested();
            config.Reload(Report);
            ValidateExecution();
            if (state["PreparedRoleResult"] == null)
                using (op.Lock())
                {
                    op.Import();
                    if (Stage == "strategy_ready" && op.Reassessment && state["Interrupted"].Text("Role") == "Fixer")
                    {
                        op.Data["InterruptedFixerCall"] = state["Interrupted"]!.DeepClone();
                        state["Interrupted"] = null;
                    }
                    var at = Stage switch
                    {
                        "verified" => "BeforeCommit",
                        "completing" => "BeforeCompletion",
                        "committing" => "CommitRecovery",
                        "fix_committed" or "clean_review" or "review_round_requested" => "AfterRound",
                        _ => "AfterRole"
                    };
                    if (Pause(at)) return Result("paused", 5, "Paused at " + at);
                    if (Stage == "completing")
                    {
                        if (!GoalAccepted || op.Required("Reviewer") || op.Required("Fixer") || !(CleanGate || LessonsFinal))
                        {
                            op.Data["Boundary"] = null;
                            Stage = "clean_review";
                        }
                        else
                        {
                            Check();
                            if (!repo.Clean) throw new InvalidOperationException("Completion requires the accepted clean repository tree.");
                            op.Finish();
                            state["Status"] = "completed";
                            Stage = "completed";
                            Save();
                            return Result("completed", 0, "Review and architecture checks passed.");
                        }
                    }
                    if (Stage == "verified")
                    {
                        if (op.Required("Reviewer")) Retain();
                        else if (op.Due("Fixer").Any()) Stage = "strategy_ready";
                        else if (op.Due("Architect").Any()) Stage = "tested";
                        else op.Data["Boundary"] = Node(new { Kind = "commit" });
                    }
                    if (Stage == "strategy_ready" && op.Reassessment) Stage = "planning";
                    Save();
                }
            if (Work["Goal"] == null)
            {
                Call("Architect", "orientation", "architecture-orientation-v1", Prompt("architect-orientation", ("CONTEXT", RepositoryContext(includeCommits: true))));
                Save();
                continue;
            }
            switch (Stage)
            {
                case "initialized":
                case "clean_review":
                case "fix_committed":
                case "review_round_requested":
                case "lessons_learned_completed":
                    Check();
                    if (!Next()) return Result("limit_reached", 4, "Review budget exhausted. Resume for a fresh budget.");
                    break;
                case "reviewing":
                    var review = Call("Reviewer", "review");
                    state["LastReview"] = review.Pick("CallId", "FinalMessage", "ReviewCycle");
                    var classification = NativeReview.Classify(review.Text("FinalMessage"));
                    if (classification.Classification == "ambiguous") Stage = "classifying";
                    else Reviewed(classification.Classification == "finding");
                    break;
                case "classifying":
                    var classifier = Call("ReviewClassifier", "classify", "review-classification-v1",
                        Prompt("review-classifier", ("REVIEW_OUTPUT", state["LastReview"].Text("FinalMessage"))));
                    Reviewed(classifier["StructuredResult"].Flag("hasFindings"));
                    break;
                case "planning":
                    var advice = Call("Architect", "advice", "architecture-advice-v3", Prompt("architect",
                        ("FINDINGS", state.Text("ActiveReviewText")), ("REPOSITORY_CONTEXT", RepositoryContext()))).Object("StructuredResult");
                    state["ActiveStrategy"] = advice.DeepClone();
                    state["ActiveWorkIds"] = advice["selectedWorkIds"]!.DeepClone();
                    if (op.Data["InterruptedFixerCall"] is { } fixer)
                    {
                        state["Interrupted"] = fixer.DeepClone();
                        op.Data["InterruptedFixerCall"] = null;
                    }
                    Stage = "strategy_ready";
                    break;
                case "strategy_ready": Fix(); break;
                case "testing": Test(); break;
                case "tested": Assess(false); break;
                case "verified": PrepareCommit(); break;
                case "committing": Commit(); break;
                case "lessons_learned_analyzing": Learn(); break;
                case "completion_assessment": Assess(true); break;
                case "completion_gates":
                    Gates();
                    ApplyAssessment();
                    Stage = "completing";
                    break;
                default: throw new InvalidDataException("Unknown checkpoint stage: " + Stage);
            }
            Save();
        }
    }

    bool Next()
    {
        if (state["Interrupted"].Text("Role") == "Critic" || state["PreparedRoleResult"].Text("Role") == "Critic")
        {
            Critique();
            return true;
        }
        var required = op.Required("Reviewer");
        if (required)
        {
            state["CleanPasses"] = 0;
            state["NeedsReview"] = true;
        }
        var used = state.Number("ReviewCyclesThisInvocation");
        var next = new ReviewCycle
        {
            Stage = Stage,
            Used = used,
            Budget = config.MaxReviewCycles,
            Clean = CleanGate,
            NeedsReview = state.Flag("NeedsReview"),
            LessonsFinal = LessonsFinal,
            HasWork = Open.Any() || Findings.Any() || state["RetainedCandidate"] != null,
            RequiredFix = !required && op.Required("Fixer")
        }.Next();
        switch (next)
        {
            case NextStep.LimitReached:
                state["Status"] = "limit_reached";
                Save();
                return false;
            case NextStep.RequiredFix: BeginWork(true); break;
            case NextStep.ProcessWork: BeginWork(); break;
            case NextStep.AssessCompletion:
                if (!repo.Clean) throw new InvalidOperationException("Unverified changes at the clean gate.");
                if (CleanGate) state["NeedsReview"] = false;
                if (StartLessons()) break;
                using (op.Lock())
                {
                    op.Import();
                    if (op.Required("Reviewer") || op.Required("Fixer")) break;
                    op.Data["Boundary"] = Node(new { Kind = "completion" });
                    Stage = GoalAccepted ? "completing" : "completion_assessment";
                    Save();
                }
                break;
            case NextStep.Review:
                if (!CleanGate && ReviewCycle.NeedsCritique(config.CriticStartAfterReviews, CompletedReviews,
                    LatestCritique?.Number("CoveredReviewCount") ?? 0, op.Due("Critic").Count()))
                {
                    Critique();
                    break;
                }
                state["ReviewCyclesThisInvocation"] = used + 1;
                state["ReviewCycle"] = Cycle + 1;
                Stage = "reviewing";
                Report($"Native review {Cycle} · invocation {used + 1}/{config.MaxReviewCycles}");
                break;
        }
        return true;
    }

    void AddFinding(string title, string description, string source)
    {
        var id = FindingLedger.Add(Ledger, title, description, source, state.Text("RunId"), Cycle, Head,
            state.Array("RoleCalls").Last().Text("CallId"), []);
        if (!state.Strings("ActiveFindingIds").Contains(id)) state.Array("ActiveFindingIds").Add(id);
        Report($"{title} · {description}");
    }

    void ResolveFindings(string reason)
    {
        foreach (var f in Findings)
        {
            f["Status"] = "resolved";
            f["Verification"] = Node(new { Reason = reason, Head, Cycle, CallId = state.Array("RoleCalls").Last().Text("CallId") });
            f["ResolvedHead"] = Head;
        }
        state["ActiveFindingIds"] = new JsonArray();
        state["ActiveReviewText"] = "";
    }

    void Reviewed(bool finding)
    {
        var review = state.Object("LastReview");
        review["HasFindings"] = finding;
        review["Head"] = Head;
        if (finding)
        {
            foreach (var previous in Ledger.Rows("Findings").Where(f => f.Text("Status") == "open"))
                previous["Status"] = "superseded";
            state["CleanPasses"] = 0;
            state["ActiveFindingIds"] = new JsonArray();
            AddFinding($"Codex review cycle {Cycle}", review.Text("FinalMessage"), "review");
            state["ActiveReviewText"] = review.Text("FinalMessage");
            state["RetainedCandidate"] = null;
            state.Remove("RequalifiedCandidate");
            BeginWork();
            return;
        }
        ResolveFindings("clean native review");
        if (state["RetainedCandidate"] != null)
        {
            state["RetainedCandidate"] = null;
            if (state.Remove("RequalifiedCandidate"))
            {
                // Approval of a ref delta does not confer Fixer success.
                // Replan any remaining orders and verify the candidate afresh.
                BeginWork(required: !Open.Any());
                return;
            }
            state["ActiveFixAttempt"] = 1;
            var result = state["LastFixerResult"];
            Stage = result == null || op.Due("Fixer").Any() ? "strategy_ready" :
                result["targetedTest"].Flag("available") && (!result["testExecution"].Flag("Passed") ||
                    !JsonNode.DeepEquals(result["testExecution"]?["Policy"], Node(config.TargetedTestRepositoryChanges))) ? "testing" : "tested";
            return;
        }
        state["CleanPasses"] = state.Text("CleanHead") == Head ? state.Number("CleanPasses") + 1 : 1;
        state["CleanHead"] = Head;
        Report($"Clean pass {state["CleanPasses"]}/{config.CleanPassesRequired} on unchanged HEAD {Head}");
        Stage = "clean_review";
    }

    void BeginWork(bool required = false)
    {
        state["ActiveFixAttempt"] = 1;
        state["Correction"] = 0;
        state["RequiredFix"] = required;
        state["ActiveWorkIds"] = new JsonArray();
        state["ActiveStrategy"] = null;
        state["LastFixerResult"] = null;
        state["Feedback"] = "None.";
        Stage = required ? "strategy_ready" : "planning";
    }

    void Retain()
    {
        Check();
        state["RetainedCandidate"] = Node(new { Backup = repo.Backup(BackupPath), Attempt = state.Number("ActiveFixAttempt"), PreHead = Head });
        state["PartialFixRecovery"] = null;
        state["CleanPasses"] = 0;
        state["NeedsReview"] = true;
        op.Data["Boundary"] = null;
        ReopenLessons();
        Stage = "review_round_requested";
        Report("Candidate retained for another native review against the same base.");
    }

    void Reject(string feedback, bool correction = false)
    {
        state["Feedback"] = feedback;
        var attempt = state.Number("ActiveFixAttempt");
        if (correction && state.Number("Correction") == 0) state["Correction"] = 1;
        else if (attempt >= config.MaxFixAttempts) { Retain(); return; }
        else
        {
            state["ActiveFixAttempt"] = attempt + 1;
            state["Correction"] = 0;
        }
        Stage = "strategy_ready";
    }

    JsonObject FixContext => Node(new
    {
        findings = state.Text("ActiveReviewText"),
        architectAdvice = state["ActiveStrategy"]?.Pick("summary", "approach", "steps", "considerations")
    }).AsObject();

    void Fix()
    {
        if (state["PartialFixRecovery"] is JsonObject backup) repo.ValidateBackup(backup);
        var feedback = state.Text("Feedback");
        state["LastFixerResult"] = null;
        var delta = feedback != "None." && Revision == 0 && Sessions.Text("Fixer") != "";
        var call = Call("Fixer", "fix", "fixer-result-v3", Prompt("fixer", ("CONTEXT", delta ? new { } : FixContext), ("FEEDBACK", feedback)));
        if (!call.Flag("Success")) return;
        foreach (var finding in Findings)
        {
            finding["FixAttempts"] = state.Number("ActiveFixAttempt");
            finding["FixerThreadId"] = call.Text("ThreadId");
            finding["FixPaths"] = state["Expected"]!["Paths"]!.DeepClone();
        }
        state["PartialFixRecovery"] = null;
        state["LastFixerResult"] = call["StructuredResult"]!.DeepClone();
        Stage = "testing";
    }

    void Assess(bool completion)
    {
        var context = new JsonObject();
        if (!completion && Sessions.Text("Architect") == "")
        {
            context = FixContext;
            context["repositoryContext"] = RepositoryContext();
        }
        var prompt = completion ? Prompt("architect-completion", ("CONTEXT", new { statePath = path, cleanPasses = state.Number("CleanPasses"), lessonsLearned = Lessons })) :
            Prompt("architect-assessment", ("CONTEXT", context), ("FIXER_RESULT", state["LastFixerResult"]));
        var record = Call("Architect", completion ? "completion" : "assessment", "architecture-assessment-v2", prompt);
        var result = record.Object("StructuredResult").DeepClone().AsObject();
        result["WorkRevision"] = Work.Number("Revision");
        result["OperatorRevision"] = record.Number("OperatorRevision");
        state["Assessment"] = result;
        if (completion)
        {
            if (result.Flag("goalComplete")) Stage = "completion_gates";
            else
            {
                op.Data["Boundary"] = null;
                state["CleanPasses"] = 0;
                BeginWork();
            }
        }
        else if (result.Flag("accept")) Stage = "verified";
        else Reject(result.Text("summary") + "\n" + string.Join("\n", result.Strings("feedback")));
    }

}
