using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal sealed partial class Engine
{
    int CompletedReviews => CompletedReviewCount(state);
    internal static int CompletedReviewCount(JsonObject run) => run.Rows("RoleCalls")
        .Where(c => c.Text("Role") == "Reviewer" && c.Flag("Success") && c.Text("CallId").Length != 0)
        .Select(c => c.Text("CallId")).Distinct(StringComparer.Ordinal).Count();

    static string Summary(string text)
    {
        var compact = Regex.Replace(Plain(text), @"\s+", " ").Trim();
        if (compact.Length <= 800) return compact;
        return compact[..(char.IsHighSurrogate(compact[798]) ? 798 : 799)].TrimEnd() + "…";
    }

    static object DiffStatistics(Repository repo, string from, string to)
    {
        int files = 0, additions = 0, deletions = 0, binaryFiles = 0;
        if (from != to)
        {
            var diff = repo.Git("diff", "--no-ext-diff", "--no-textconv", "--numstat", from, to, "--");
            foreach (var row in diff.Split('\n', StringSplitOptions.RemoveEmptyEntries))
            {
                var fields = row.Split('\t', 3);
                if (fields.Length != 3) throw new InvalidDataException("Malformed Git diff statistics.");
                files++;
                if (fields[0] == "-" || fields[1] == "-") binaryFiles++;
                else
                {
                    additions = checked(additions + int.Parse(fields[0]));
                    deletions = checked(deletions + int.Parse(fields[1]));
                }
            }
        }
        return new { files, additions, deletions, binaryFiles };
    }

    // The retrospective is a projection of this run. Keep repeated attempts,
    // but never send transcripts, diagnostics or an earlier analysis as evidence.
    internal static JsonObject Retrospective(JsonObject run, Repository repo)
    {
        var calls = run.Rows("RoleCalls").Where(c => c.Text("Role") != "LessonsLearned").ToArray();
        var byCycle = calls.ToLookup(c => c.Number("ReviewCycle"));
        var findings = run.Object("Ledger").Rows("Findings")
            .Where(f => f.Text("Source") == "review" && f.Text("RunId") == run.Text("RunId"))
            .ToLookup(f => f.Number("ReviewCycle"));
        var failures = calls.Where(c => !c.Flag("Success")).Select(c => new
        {
            role = c.Text("Role"),
            callId = c.Text("CallId"),
            failureKind = c.Text("FailureKind")
        }).ToArray();
        var cycles = new JsonArray();
        int findingReviews = 0, cleanReviews = 0, architectRejections = 0;
        for (int cycle = 1; cycle <= run.Number("ReviewCycle"); cycle++)
        {
            var round = byCycle[cycle];
            var review = round.LastOrDefault(c => c.Text("Role") == "Reviewer");
            string reviewerResult = "not_recorded";
            if (review != null)
            {
                reviewerResult = review.Flag("Success")
                    ? NativeReview.Classify(review.Text("FinalMessage")).Classification : "technical_failure";
                if (reviewerResult == "ambiguous")
                {
                    var classifier = round.LastOrDefault(c => c.Text("Role") == "ReviewClassifier" && c.Flag("Success"));
                    reviewerResult = classifier == null ? findings[cycle].Any() ? "finding" : "unclassified"
                        : classifier["StructuredResult"].Flag("hasFindings") ? "finding" : "clean";
                }
            }
            if (reviewerResult == "clean") cleanReviews++;
            if (reviewerResult == "finding") findingReviews++;
            var assessments = round.Where(c => c.Text("Role") == "Architect" && c.Text("Phase") == "assessment")
                .Select(c => new
                {
                    callId = c.Text("CallId"),
                    success = c.Flag("Success"),
                    accept = c.Flag("Success") ? (bool?)c["StructuredResult"].Flag("accept") : null,
                    summary = Summary(c["StructuredResult"].Text("summary")),
                    feedback = (c["StructuredResult"]?["feedback"] as JsonArray ?? [])
                        .Select(line => Summary(line!.GetValue<string>()))
                }).ToArray();
            architectRejections += assessments.Count(a => a.accept == false);
            var results = findings[cycle].Select(f => new
            {
                title = f.Text("Title"),
                description = Summary(f.Text("Description")),
                locations = (f["Locations"] as JsonArray ?? []).Select(l => $"{l.Text("path")}:{l.Text("line")}"),
                resolutionCommit = f.Text("ResolvedHead") == f.Text("Head") ? "" : f.Text("ResolvedHead")
            }).ToArray();
            cycles.Add(Node(new
            {
                cycle,
                head = review.Text("RepositoryHead"),
                reviewerResult,
                reviewerSummary = Summary(review.Text("FinalMessage")),
                findings = results,
                architectSummaries = round.Where(c => c.Text("Role") == "Architect" && c.Text("Phase") == "advice")
                    .Select(c => Summary(c["StructuredResult"].Text("summary"))),
                fixerAttempts = round.Where(c => c.Text("Role") == "Fixer").Select(c => new
                {
                    callId = c.Text("CallId"),
                    success = c.Flag("Success"),
                    attempt = c.Number("Attempt"),
                    correction = c.Number("Correction"),
                    summary = Summary(c["StructuredResult"].Text("summary"))
                }),
                architectAssessments = assessments,
                resolutionCommits = results.Select(f => f.resolutionCommit).Where(id => id.Length > 0).Distinct()
            }));
        }
        var comparison = run.Text("ReviewBaseCommit");
        var start = run.Text("StartHead");
        var current = run.Text("CurrentHead");
        return Node(new
        {
            counts = new
            {
                cycles = cycles.Count,
                nativeReviews = calls.Count(c => c.Text("Role") == "Reviewer"),
                findingReviews,
                cleanReviews,
                fixerCalls = calls.Count(c => c.Text("Role") == "Fixer"),
                architectRejections,
                technicalFailures = failures.Length
            },
            diff = new
            {
                initial = DiffStatistics(repo, comparison, start),
                loopGrowth = DiffStatistics(repo, start, current),
                final = DiffStatistics(repo, comparison, current)
            },
            cycles,
            technicalFailures = failures
        }).AsObject();
    }

    internal static void RegisterVerifiedCommit(JsonObject run, string id)
    {
        if (!run.Strings("LoopCommits").Contains(id, StringComparer.OrdinalIgnoreCase))
            run.Array("LoopCommits").Add(id);
    }

    static int CommitCount(JsonObject run) => run.Strings("LoopCommits").Distinct(StringComparer.OrdinalIgnoreCase).Count();

    internal static bool LessonsEligible(JsonObject run, Repository repo, int threshold) =>
        threshold > 0 && run["LessonsLearned"].Text("Status") is "" or "pending" && CommitCount(run) >= threshold &&
        repo.Git("ls-tree", "--name-only", run.Text("CurrentHead"), "--", "AGENTS.md") == "AGENTS.md";

    bool StartLessons()
    {
        if (!LessonsEligible(state, repo, config.LessonsLearnedCommitThreshold)) return false;
        state["LessonsLearned"] = Node(new
        {
            Status = "analyzing",
            Attempt = (Lessons?.Number("Attempt") ?? 0) + 1,
            TriggerHead = Head,
            TriggerCommitCount = CommitCount(state),
            ReviewAfterCommit = config.ReviewAfterLessonsLearnedCommit
        });
        Stage = "lessons_learned_analyzing";
        return true;
    }

    void ReopenLessons()
    {
        if (Lessons?.Text("Status") == "implementing") Lessons["Status"] = "pending";
    }

    string CommitHistory() => string.Join('\n', state.Strings("LoopCommits").Distinct(StringComparer.OrdinalIgnoreCase)
        .Select(id => $"- {id} {Plain(repo.Git("show", "-s", "--format=%s", id))}"));

    void Critique()
    {
        var unfinished = !repo.Clean;
        if (unfinished)
        {
            if (state["RetainedCandidate"] is not JsonObject retained)
                throw new InvalidOperationException("The Critic cannot inspect unrelated uncommitted changes.");
            var backup = retained.Object("Backup");
            repo.ValidateBackup(backup);
            repo.AssertUnchanged(backup.Object("Snapshot"));
        }
        var covered = CompletedReviews;
        var context = RepositoryContext();
        context["UnfinishedFixerWork"] = unfinished;
        context["CriticStartAfterReviews"] = config.CriticStartAfterReviews;
        context["Stage"] = Stage;
        var interrupted = state["Interrupted"];
        var requests = op.Due("Critic").Where(r => interrupted.Text("Role") != "Critic" ||
            interrupted!.Strings("OperatorMessageIds").Contains(r.Text("Id"))).Select(r => r.Pick("Id", "Message")).ToArray();
        var prompt = Prompt("critic", ("CONTEXT", context), ("OPERATOR_REQUESTS", requests),
            ("REVIEWER_INSTRUCTIONS", Guidance), ("RETROSPECTIVE", Retrospective(state, repo)),
            ("COMMITS", CommitHistory()), ("ROLE_CALLS", state.Rows("RoleCalls").Select(c =>
                c.Pick("CallId", "Role", "Success", "StartedAt", "FinishedAt", "Usage", "ResultPath", "CriticId"))),
            ("CRITIQUES", state["Critiques"]));
        Report($"Critic due after {covered} completed native reviews (operator requests: {requests.Length}).");
        var record = Call("Critic", "critique", "critic-v2", prompt);
        record["CoveredReviewCount"] = covered;
        state.Array("Critiques").Add(record.Pick("CallId", "StructuredResult", "CoveredReviewCount"));
        foreach (var role in new[] { "Reviewer", "Architect", "Fixer" })
            Report($"Critic to {role}: {record["StructuredResult"].Text(role.ToLowerInvariant() + "Feedback")}");
    }

    void Learn()
    {
        if (!repo.Clean || Head != Lessons.Text("TriggerHead"))
            throw new InvalidOperationException("The clean gate changed before lessons-learned analysis.");
        var count = CommitCount(state);
        Report($"Retrospective triggered after {count} verified loop commits.");
        var prompt = Prompt("lessons-learned", ("REVIEW_CYCLE_COUNT", Cycle), ("COMMIT_COUNT", count),
            ("START_HEAD", state.Text("StartHead")), ("CURRENT_HEAD", Head), ("LOOP_COMMITS", CommitHistory()),
            ("RUN_RETROSPECTIVE", Retrospective(state, repo)));
        var result = Call("LessonsLearned", "lessons", "lessons-learned-v2", prompt).Object("StructuredResult");
        Lessons!["Result"] = result.DeepClone();
        var changes = result.Rows("changes").ToArray();
        Report($"Retrospective: {result.Text("summary")} · {changes.Length} guidance change(s).");
        if (changes.Length > 0)
        {
            foreach (var change in changes) AddFinding(change.Text("title"), change.ToJsonString(), "lessons");
            state["ActiveReviewText"] = result.ToJsonString();
            Lessons["Status"] = "implementing";
            Report($"Implementing {changes.Length} retrospective guidance change(s) through the normal fix workflow.");
            BeginWork();
        }
        else
        {
            Lessons["Status"] = "completed";
            Lessons["CompletedHead"] = Head;
            Stage = "lessons_learned_completed";
        }
    }
}
