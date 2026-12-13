using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public sealed class RetrospectiveTests
{
    static readonly object Critic = new
    {
        result = """{"schemaVersion":"2.0","reviewerFeedback":"Review siblings.","architectFeedback":"Recheck scope.","fixerFeedback":"Preserve binaries."}"""
    };

    static readonly object AdviceWithoutOrder = new
    {
        result = """{"schemaVersion":"3.0","summary":"Adjust guidance","approach":"Consolidate","steps":[],"considerations":[],"orders":[],"selectedWorkIds":[]}"""
    };

    static readonly object Accepted = new
    {
        result = """{"schemaVersion":"2.0","accept":true,"summary":"Evidence supports closure","feedback":[],"commitMessage":{"subject":"Adjust guidance","rationale":"Keep current","changes":["Update instructions"]},"newOrders":[],"workOutcomes":[],"goalComplete":true}"""
    };

    static JsonObject Analysis(bool changes)
    {
        var guidance = new[] {
            new { title = "Update", action = "update", surface = "agents_md", path = "AGENTS.md" },
            new { title = "Combine", action = "consolidate", surface = "repository_skill", path = ".agents/skills/maintenance/SKILL.md" },
            new { title = "Remove", action = "delete", surface = "repository_skill", path = ".agents/skills/obsolete/SKILL.md" }
        };
        return Node(new
        {
            result = JsonSerializer.Serialize(new
            {
                schemaVersion = "2.0",
                summary = "Check instructions",
                diagnosis = new { summary = "Broader reviews extended discovery", causes = new JsonArray(), guidanceAssessment = new JsonArray() },
                changes = guidance.Take(changes ? 3 : 0).Select(c => new
                {
                    c.title,
                    c.action,
                    c.surface,
                    targets = new[] { c.path },
                    outcome = "Keep guidance current",
                    rationale = "Overlapping rules",
                    futureUse = "All branches",
                    evidence = new[] { "README.txt" }
                })
            })
        }).AsObject();
    }

    [Fact]
    public void CriticContractRequiresExactlyThreeNonblankIndependentResponses()
    {
        var schema = Path.Join(AppContext.BaseDirectory, "schemas", "critic-v2.schema.json");
        var value = JsonNode.Parse(Node(Critic).Text("result"))!.AsObject();
        CodexClient.Validate(value, schema);
        foreach (var key in new[] { "reviewerFeedback", "architectFeedback", "fixerFeedback" })
            foreach (var bad in new[] { null, "", "   " })
            {
                var broken = value.DeepClone().AsObject();
                if (bad == null) broken.Remove(key);
                else broken[key] = bad;
                Assert.Throws<InvalidDataException>(() => CodexClient.Validate(broken, schema));
            }
        value["schemaVersion"] = "1.0";
        Assert.Throws<InvalidDataException>(() => CodexClient.Validate(value, schema));
        var old = value.DeepClone().AsObject();
        old.Remove("fixerFeedback");
        Assert.Throws<InvalidDataException>(() => CodexClient.Validate(old, schema));
        Assert.Null(old["fixerFeedback"]);
        value["schemaVersion"] = "2.0";
        value["accept"] = true;
        Assert.Throws<InvalidDataException>(() => CodexClient.Validate(value, schema));
    }

    [Fact]
    public void CountsUniqueSuccessfulNativeReviewsAndHonorsThresholdChanges()
    {
        var calls = new JsonArray();
        var run = new JsonObject { ["RoleCalls"] = calls };
        for (int i = 1; i <= 5; i++)
            calls.Add(Node(new { Role = "Reviewer", Success = true, CallId = $"review-{i}" }));
        calls.Add(calls[0]!.DeepClone());
        calls.Add(Node(new { Role = "Reviewer", Success = false, CallId = "failed" }));
        calls.Add(Node(new { Role = "ReviewClassifier", Success = true, CallId = "classifier" }));
        int count = Engine.CompletedReviewCount(run);
        Assert.Equal(5, count);
        Assert.False(ReviewCycle.NeedsCritique(0, count, 0, 0));
        Assert.False(ReviewCycle.NeedsCritique(6, count, 0, 0));
        Assert.True(ReviewCycle.NeedsCritique(5, count, 0, 0));
        Assert.False(ReviewCycle.NeedsCritique(1, count, 5, 0));
        Assert.True(ReviewCycle.NeedsCritique(0, count, 5, 1));
    }

    [Fact]
    public void RetrospectiveIncludesEveryCycleAndRepeatedAttemptWithoutTranscriptsOrEarlierAnalyses()
    {
        using var f = new Fixture();
        File.WriteAllText(Path.Join(f.Repo, "initial.txt"), "initial scope");
        f.Git("add", "initial.txt");
        f.Git("commit", "-qm", "start reviewed work");
        var start = f.Git("rev-parse", "HEAD");
        File.WriteAllText(Path.Join(f.Repo, "growth.txt"), "loop growth");
        f.Git("add", "growth.txt");
        f.Git("commit", "-qm", "resolve serial finding");
        var head = f.Git("rev-parse", "HEAD");
        var calls = new JsonArray();
        void Add(string role, int cycle, string phase, string text, bool success = true, bool accept = true) =>
            calls.Add(Node(new
            {
                Role = role,
                ReviewCycle = cycle,
                Phase = phase,
                Success = success,
                CallId = "id" + calls.Count,
                RepositoryHead = cycle == 3 ? head : start,
                FinalMessage = text,
                JsonlPath = "secret-jsonl",
                ResultPath = "secret-result",
                Attempts = new[] { "secret-attempt" },
                Usage = new { reasoning = "secret-reasoning" },
                FailureKind = success ? "" : "cli_error",
                FailureReason = "secret-stderr",
                StructuredResult = new { summary = text, accept, feedback = new[] { "Cover both." } }
            }));
        Add("Reviewer", 1, "review", "No findings.");
        Add("Reviewer", 2, "review", "- [P2] Enforce sibling invariant in src/A.cs:10");
        Add("Architect", 2, "advice", "Both paths.");
        Add("Architect", 2, "advice", "New evidence.");
        Add("Architect", 2, "advice", "Narrower scope.");
        Add("Fixer", 2, "fix", "First path.");
        Add("Architect", 2, "assessment", "Missing sibling.", accept: false);
        Add("Fixer", 2, "fix", "Sibling covered.");
        Add("Fixer", 2, "fix", "", success: false);
        Add("Architect", 2, "assessment", "Complete.");
        Add("Reviewer", 3, "review", "No issues found.");
        Add("LessonsLearned", 3, "lessons", "secret-old-analysis");
        var run = Node(new
        {
            ReviewCycle = 3,
            RunId = "run",
            ReviewBaseCommit = f.Head,
            StartHead = start,
            CurrentHead = head,
            RoleCalls = calls,
            Ledger = new
            {
                Findings = new[]
            {
                new { RunId = "run", Source = "review", ReviewCycle = 2, Title = "Sibling", Description = "A related path", ResolvedHead = head },
                new { RunId = "run", Source = "lessons", ReviewCycle = 2, Title = "secret-old-finding", Description = "", ResolvedHead = "" },
                new { RunId = "other", Source = "review", ReviewCycle = 2, Title = "secret-old-run", Description = "", ResolvedHead = "" }
            }
            }
        }).AsObject();
        var evidence = Engine.Retrospective(run, new Repository(f.Repo));
        Assert.DoesNotContain("secret-", evidence.ToJsonString());
        var counts = evidence.Object("counts");
        Assert.Equal(3, counts.Number("cycles"));
        Assert.Equal(3, counts.Number("nativeReviews"));
        Assert.Equal(2, counts.Number("cleanReviews"));
        Assert.Equal(1, counts.Number("findingReviews"));
        Assert.Equal(3, counts.Number("fixerCalls"));
        Assert.Equal(1, counts.Number("architectRejections"));
        Assert.Equal(1, counts.Number("technicalFailures"));
        var rounds = evidence.Rows("cycles").ToArray();
        Assert.Equal([1, 2, 3], rounds.Select(r => r.Number("cycle")));
        Assert.Equal(start, rounds[0].Text("head"));
        Assert.Equal(start, rounds[1].Text("head"));
        Assert.Equal("clean", rounds[0].Text("reviewerResult"));
        Assert.Equal("finding", rounds[1].Text("reviewerResult"));
        Assert.Equal(3, rounds[1].Array("fixerAttempts").Count);
        Assert.Equal(2, rounds[1].Array("architectAssessments").Count);
        Assert.Equal(["Both paths.", "New evidence.", "Narrower scope."], rounds[1].Strings("architectSummaries"));
        Assert.Equal([head], rounds[1].Strings("resolutionCommits"));
        foreach (var key in new[] { "initial", "loopGrowth", "final" })
        {
            var diff = evidence.Object("diff").Object(key);
            Assert.Equal(key == "final" ? 2 : 1, diff.Number("files"));
            Assert.Equal(key == "final" ? 2 : 1, diff.Number("additions"));
        }
    }

    [Fact]
    public void EligibilityRequiresDistinctVerifiedCommitsAndTrackedRootGuidance()
    {
        using var f = new Fixture();
        var repo = new Repository(f.Repo);
        var run = new JsonObject { ["LoopCommits"] = new JsonArray(), ["CurrentHead"] = f.Head };
        Engine.RegisterVerifiedCommit(run, f.Head);
        Engine.RegisterVerifiedCommit(run, f.Head.ToUpperInvariant());
        Assert.Equal([f.Head], run.Strings("LoopCommits"));
        File.WriteAllText(Path.Join(f.Repo, "AGENTS.md"), "root");
        Assert.False(Engine.LessonsEligible(run, repo, 1));
        f.Git("add", ".");
        f.Git("commit", "-qm", "track instructions");
        run["CurrentHead"] = repo.Head;
        Assert.False(Engine.LessonsEligible(run, repo, 0));
        Assert.False(Engine.LessonsEligible(run, repo, 2));
        Assert.True(Engine.LessonsEligible(run, repo, 1));
        run["LessonsLearned"] = new JsonObject { ["Status"] = "completed" };
        Assert.False(Engine.LessonsEligible(run, repo, 1));
    }

    [Theory]
    [InlineData(false, "changes")]
    [InlineData(true, "changes")]
    [InlineData(true, "no-op")]
    [InlineData(false, "empty")]
    [InlineData(false, "mutation")]
    [InlineData(false, "rejected")]
    public async Task LessonsUseVerifiedWorkflowAndCapturedReviewPolicy(bool after, string scenario)
    {
        using var f = new Fixture(agents: true);
        f.Configure(lessons: 1, after: after, max: scenario == "rejected" ? 2 : 4);
        var obsolete = Path.Join(f.Repo, ".agents/skills/obsolete/SKILL.md");
        Directory.CreateDirectory(Path.GetDirectoryName(obsolete)!);
        File.WriteAllText(obsolete, "obsolete");
        f.Git("add", ".");
        f.Git("commit", "-qm", "starting guidance");
        var analysis = Analysis(scenario != "empty");
        var repair = Node(f.Repair(mutate: false)).AsObject();
        if (scenario == "mutation")
            analysis["mutations"] = Node(new[] { new { path = "AGENTS.md", content = "unsafe" } });
        if (scenario != "no-op")
            repair["mutations"] = Node(new object[] {
                new { path = "AGENTS.md", content = "updated" },
                new { path = ".agents/skills/maintenance/SKILL.md", content = "combined" },
                new { path = ".agents/skills/obsolete/SKILL.md", delete = true }
            });
        List<object> queue = [Finding, Advice, f.Repair(), Accept, Clean, analysis];
        if (scenario is not ("empty" or "mutation"))
            queue.AddRange([AdviceWithoutOrder, repair, scenario == "rejected" ? Reject : Accepted]);
        bool rereview = after && scenario == "changes";
        if (rereview) queue.Add(Clean);
        f.Queue(queue.ToArray());
        var response = await f.Run(scenario switch { "mutation" => 2, "rejected" => 4, _ => 0 },
            "--speed", scenario == "empty" ? "fast" : "standard");
        f.Drained();
        var state = Runs.Read(response.Text("StatePath"));
        var lessons = state.Object("LessonsLearned");
        Assert.Equal(1, lessons.Number("Attempt"));
        Assert.Equal(1, lessons.Number("TriggerCommitCount"));
        Assert.Equal(after, lessons.Flag("ReviewAfterCommit"));
        var call = Assert.Single(f.Calls, c => c.Text("schemaPath").EndsWith("lessons-learned-v2.schema.json"));
        Assert.Contains("Native review cycles completed: 2", call.Text("prompt"));
        Assert.Contains("Repair export", call.Text("prompt"));
        Assert.Contains("\"diff\"", call.Text("prompt"));
        Assert.Equal(rereview ? 3 : 2, f.Calls.Count(c => c.Text("callKind") == "review"));
        if (scenario == "mutation")
        {
            Assert.Equal("unsafe", File.ReadAllText(Path.Join(f.Repo, "AGENTS.md")));
            Assert.Contains("changed", response.Text("Reason"));
            return;
        }
        if (scenario == "rejected")
        {
            Assert.Equal("pending", lessons.Text("Status"));
            Assert.Equal("review_round_requested", state.Text("Stage"));
            Assert.NotNull(state["RetainedCandidate"]);
            Assert.All(state.Object("Ledger").Rows("Findings").Where(x => x.Text("Source") == "lessons"),
                item => Assert.Equal("open", item.Text("Status")));
            return;
        }
        Assert.Equal("completed", lessons.Text("Status"));
        Assert.Equal(f.Git("rev-parse", "HEAD"), lessons.Text("CompletedHead"));
        Assert.Equal(scenario == "changes" ? 2 : 1, state.Array("LoopCommits").Count);
        Assert.Empty(f.Git("status", "--porcelain"));
        if (scenario == "empty")
        {
            Assert.Contains("service_tier='fast'", call.Strings("arguments"));
            Assert.Single(File.ReadAllLines(f.Gate));
            return;
        }
        Assert.Equal(2, File.ReadAllLines(f.Gate).Length);
        Assert.Equal(2, File.ReadAllLines(f.Test).Length);
        var advice = f.Calls.Last(c => c.Text("schemaPath").Contains("architecture-advice"));
        Assert.Contains("Broader reviews extended discovery", advice.Text("prompt"));
        Assert.Contains("repository_skill", advice.Text("prompt"));
        Assert.DoesNotContain("Broader reviews extended discovery", f.Calls.Last(c => c.Text("schemaPath").Contains("assessment")).Text("prompt"));
        Assert.Equal(3, state.Object("Ledger").Rows("Findings").Count(x => x.Text("Source") == "lessons"));
        var evidence = ReviewCycle.LessonsEvidence(false, "completed", state.Text("CurrentHead"),
            lessons.Text("TriggerHead"), lessons.Text("CompletedHead"), after);
        if (scenario == "changes")
        {
            Assert.Equal(after ? "" : "final retrospective guidance change verified", evidence);
            Assert.False(File.Exists(obsolete));
            Assert.Equal("combined", File.ReadAllText(Path.Join(f.Repo, ".agents/skills/maintenance/SKILL.md")));
        }
        else Assert.Contains("without a commit", evidence);
    }

    static bool IsCritic(JsonObject call) => call.Text("schemaPath").EndsWith("critic-v2.schema.json");

    [Fact]
    public async Task BudgetDefersOverdueCriticismAndSuccessfulCompletionTakesPrecedence()
    {
        using var f = new Fixture();
        f.Configure(passes: 3, max: 1, critic: 1);
        f.Queue(Clean);
        var limited = await f.Run(4);
        f.Drained();
        Assert.DoesNotContain(f.Calls, IsCritic);
        var path = limited.Text("StatePath");
        var state = Runs.Read(path).AsObject();
        var review = state.Rows("RoleCalls").Single(c => c.Text("Role") == "Reviewer");
        for (int i = 2; i <= 41; i++)
        {
            var old = review.DeepClone().AsObject();
            old["CallId"] = "previous-" + i;
            old["ReviewCycle"] = i;
            state.Array("RoleCalls").Add(old);
        }
        state["ReviewCycle"] = 41;
        Write(path, state);
        f.Configure(passes: 3, critic: 5);
        f.Queue(Critic, Clean, Critic, Clean);
        var done = await f.Run();
        f.Drained();
        Assert.Equal(43, done.Number("ReviewCycles"));
        Assert.Equal(3, done.Number("CleanPasses"));
        var calls = f.Calls.Where(IsCritic).ToArray();
        Assert.Equal(2, calls.Length);
        Assert.All(calls, c => Assert.Equal("exec", c.Text("callKind")));
        Assert.Contains("fixture-guidance", calls[0].Text("prompt"));
        Assert.Contains("\"CriticStartAfterReviews\":5", calls[0].Text("prompt"));
        Assert.Contains("Review siblings.", calls[1].Text("prompt"));
        Assert.Contains("Recheck scope.", calls[1].Text("prompt"));
        Assert.Contains("Preserve binaries.", calls[1].Text("prompt"));
        var final = Runs.Read(path);
        Assert.Equal([41, 42], final.Rows("Critiques").Select(c => c.Number("CoveredReviewCount")));
        Assert.Equal([41, 42], final.Rows("RoleCalls").Where(c => c.Text("Role") == "Critic").Select(c => c.Number("CoveredReviewCount")));
        Assert.Null(final.Object("Sessions")["Critic"]);
    }

    [Fact]
    public async Task CriticWaitsForRepeatedAssessmentsRestoresMutationsAndRoutesOnlyAddressedFeedback()
    {
        using var f = new Fixture();
        f.Configure(critic: 1, attempts: 2);
        var mutated = Node(Critic).AsObject();
        mutated["mutations"] = Node(new[] { new { path = "README.txt", content = "critic" }, new { path = "stray", content = "critic" } });
        f.Queue(Finding, Advice, f.Repair(), Reject, f.Repair(text: "first"), Accept,
            mutated, Finding, AdviceWithoutOrder, f.Repair(text: "second"), Accepted, Critic, Clean);
        var response = await f.Run();
        f.Drained();
        Assert.False(File.Exists(Path.Join(f.Repo, "stray")));
        Assert.Equal("second", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        var calls = f.Calls;
        var first = System.Array.FindIndex(calls, IsCritic);
        Assert.Equal(2, calls.Take(first).Count(c => c.Text("schemaPath").Contains("assessment")));
        Assert.Equal(2, calls.Count(IsCritic));
        var critic = calls[first].Text("prompt");
        Assert.Contains("\"architectRejections\":1", critic);
        Assert.Contains("\"fixerCalls\":2", critic);
        Assert.Contains("\"ResultPath\"", critic);
        Assert.Contains("\"UnfinishedFixerWork\":false", critic);
        var reviewer = string.Join("\n", calls[first + 1].Strings("arguments"));
        Assert.Contains("Review siblings.", reviewer);
        Assert.DoesNotContain("Recheck scope.", reviewer);
        Assert.DoesNotContain("Preserve binaries.", reviewer);
        foreach (var i in new[] { first + 2, first + 4 })
        {
            Assert.Equal("resume", calls[i].Text("callKind"));
            Assert.Contains("Recheck scope.", calls[i].Text("prompt"));
            Assert.DoesNotContain("Review siblings.", calls[i].Text("prompt"));
            Assert.DoesNotContain("Preserve binaries.", calls[i].Text("prompt"));
        }
        var fixer = calls[first + 3];
        Assert.Equal("resume", fixer.Text("callKind"));
        Assert.Contains("Preserve binaries.", fixer.Text("prompt"));
        Assert.DoesNotContain("Recheck scope.", fixer.Text("prompt"));
        Assert.DoesNotContain("Review siblings.", fixer.Text("prompt"));
        Assert.Null(Runs.Read(response.Text("StatePath")).Object("Sessions")["Critic"]);
    }

    [Fact]
    public async Task FailedCriticKeepsTheOwnedCandidateThenResumesItsThreadExactlyOnce()
    {
        using var f = new Fixture();
        f.Configure(critic: 1, attempts: 1);
        var failed = Node(Critic).AsObject();
        failed["exitCode"] = 124;
        failed["threadId"] = "critique-interrupted";
        failed["mutations"] = Node(new object[] {
            new { path = "README.txt", content = "unexpected" },
            new { path = "added.txt", delete = true },
            new { path = "unrelated", content = "analysis" }
        });
        f.Queue(Finding, Advice, f.Repair(), Reject, failed, failed, failed);
        var result = await f.Run(2);
        f.Drained();
        Assert.Contains("Critic", result.Text("Reason"));
        Assert.Contains("timeout", result.Text("Reason"));
        var path = result.Text("StatePath");
        var saved = Runs.Read(path);
        Assert.NotNull(saved["RetainedCandidate"]);
        Assert.Empty(saved.Array("Critiques"));
        var active = saved.Object("ActiveRoleCall");
        Assert.Equal(3, saved.Rows("RoleCalls").Last().Array("Attempts").Count);
        Assert.Equal("Critic", active.Text("Role"));
        Assert.Equal("critique-interrupted", active.Text("ThreadId"));
        Assert.False(File.Exists(Path.Join(f.Repo, "unrelated")));
        Assert.Equal("fixed", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        Assert.Equal("retained", File.ReadAllText(Path.Join(f.Repo, "added.txt")));
        f.Configure(critic: 0);
        f.Queue(Critic, Clean, Accept, Clean);
        await f.Run();
        f.Drained();
        var calls = f.Calls.Where(IsCritic).ToArray();
        Assert.Equal(4, calls.Length);
        Assert.Equal("resume", calls[^1].Text("callKind"));
        Assert.Equal("critique-interrupted", calls[^1].Text("resumeThreadId"));
        Assert.Contains("\"UnfinishedFixerWork\":true", calls[^1].Text("prompt"));
        var final = Runs.Read(path);
        Assert.Equal(active.Text("CallId"), Assert.Single(final.Rows("Critiques")).Text("CallId"));
        Assert.Null(final.Object("Sessions")["Critic"]);
        Assert.Null(final["RetainedCandidate"]);
        Assert.Single(final.Rows("RoleCalls"), c => c.Text("Role") == "Fixer");
    }

    [Fact]
    public async Task UnrelatedChangesStopTheRunBeforeStartingAnOverdueCritic()
    {
        using var f = new Fixture();
        f.Configure(passes: 2, max: 1, critic: 1);
        f.Queue(Clean);
        await f.Run(4);
        File.WriteAllText(Path.Join(f.Repo, "unowned"), "operator");
        var failed = await f.Run(2);
        Assert.Contains("changed", failed.Text("Reason"));
        Assert.DoesNotContain(f.Calls, IsCritic);
        Assert.Equal("operator", File.ReadAllText(Path.Join(f.Repo, "unowned")));
    }

    [Fact]
    public async Task DurableCriticSuccessIsAppliedOnceWithoutCallingTheModelAgain()
    {
        using var f = new Fixture();
        f.Configure(passes: 2, max: 1, critic: 1);
        f.Queue(Clean);
        var path = (await f.Run(4)).Text("StatePath");
        var state = Runs.Read(path);
        state["PreparedRoleResult"] = Node(new
        {
            CallId = "saved-critique",
            Role = "Critic",
            Phase = "critique",
            ReviewCycle = 1,
            RepositoryHead = f.Head,
            Success = true,
            OperatorMessageIds = new JsonArray(),
            StructuredResult = JsonNode.Parse(Node(Critic).Text("result"))
        });
        Write(path, state);
        f.Queue(Clean);
        await f.Run();
        f.Drained();
        var final = Runs.Read(path);
        Assert.Null(final["PreparedRoleResult"]);
        Assert.Equal("saved-critique", Assert.Single(final.Rows("Critiques")).Text("CallId"));
        Assert.Single(final.Rows("RoleCalls"), c => c.Text("CallId") == "saved-critique");
        Assert.DoesNotContain(f.Calls, IsCritic);
        Assert.Contains("Review siblings.", string.Join(" ", f.Calls.Last(c => c.Text("callKind") == "review").Strings("arguments")));
    }

    [Fact]
    public async Task NewerAcceptedRunSupersedesOldInterruptedCriticWithOrWithoutRecoveryPointer()
    {
        using var f = new Fixture();
        f.Configure(passes: 2, max: 1, critic: 1);
        f.Queue(Clean);
        var oldPath = (await f.Run(4)).Text("StatePath");
        var repo = new Repository(f.Repo);
        var old = Runs.Read(oldPath).AsObject();
        old["ActiveRoleCall"] = Node(new
        {
            Role = "Critic",
            CallId = "old-critic",
            ThreadId = "old-thread",
            Phase = "critique",
            Before = old["Expected"],
            Backup = repo.Backup(old.Text("RunRoot"))
        });
        old["Status"] = "failed";
        Write(oldPath, old);
        var bytes = File.ReadAllBytes(oldPath);
        File.WriteAllText(Path.Join(f.Repo, "README.txt"), "accepted newer work");
        f.Git("commit", "-qam", "accepted newer work");
        var head = repo.Head;
        f.Configure(passes: 2, critic: 0);
        f.Queue(Clean, Clean);
        var accepted = await f.Run(0, "--new");
        var last = accepted.Text("StatePath");
        Assert.NotEqual(oldPath, last);
        foreach (bool withPointer in new[] { false, true })
        {
            if (withPointer)
                Write(Path.Join(f.Home, "analysis-" + Runs.Id(repo.Root) + ".json"),
                    Node(new { Path = oldPath, CallId = "old-critic" }));
            f.Queue(Clean, Clean);
            var result = await f.Run(0, "--reviewer-instructions", "Updated guidance " + withPointer);
            f.Drained();
            Assert.Equal(last, result.Text("StatePath"));
            Assert.Equal(2, result.Number("CleanPasses"));
            Assert.Equal(head, repo.Head);
            Assert.Equal(bytes, File.ReadAllBytes(oldPath));
            Assert.Equal("accepted newer work", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        }
        Assert.DoesNotContain(f.Calls, IsCritic);
        Assert.Equal(6, Runs.Read(last).Number("ReviewCycle"));
    }

    [Fact]
    public async Task LegacyAnalysisCheckpointsNeverAuthorizeReconstructionOrCleanup()
    {
        using var f = new Fixture();
        f.Configure(passes: 2, max: 1, critic: 1);
        f.Queue(Clean);
        var path = (await f.Run(4)).Text("StatePath");
        var baseline = Runs.Read(path);
        var repo = new Repository(f.Repo);
        var count = f.Calls.Length;
        var snapshot = repo.Snapshot();
        var legacy = baseline.Pick("RunId", "Branch", "RepoPath", "RunRoot", "CurrentHead", "Speed",
            "ReviewBase", "ReviewBaseSetting", "ReviewBaseCommit");
        legacy["SchemaVersion"] = "2.0";
        legacy["Status"] = "failed";
        legacy["Stage"] = "reviewing";
        legacy["ReviewCycle"] = 1;
        legacy["ActiveCriticCall"] = Node(new
        {
            Role = "Critic",
            CallId = "critic-0010",
            RepositoryHead = f.Head,
            IndexFingerprint = snapshot["IndexFingerprint"],
            RefsFingerprint = snapshot["RefsFingerprint"]
        });
        async Task Refuse()
        {
            Write(path, legacy);
            var before = repo.Snapshot();
            var bytes = File.ReadAllBytes(path);
            var failed = await f.Run(2);
            Assert.Contains("Incompatible checkpoint", failed.Text("Reason"));
            Assert.Equal(count, f.Calls.Length);
            Assert.Equal(bytes, File.ReadAllBytes(path));
            repo.AssertUnchanged(before);
        }
        f.Git("update-index", "--assume-unchanged", "README.txt");
        await Refuse();
        f.Git("update-index", "--no-assume-unchanged", "README.txt");
        f.Git("branch", "user");
        f.Git("update-ref", "refs/codex/other-metadata", f.Head);
        File.WriteAllText(Path.Join(f.Repo, "untracked"), "preserve");
        File.WriteAllText(Path.Join(f.Repo, "README.txt"), "staged");
        f.Git("add", "README.txt");
        File.WriteAllText(Path.Join(f.Repo, "README.txt"), "unfinished fixer work");
        legacy["ActiveRoleCall"] = Node(new { Role = "Fixer", CallId = "fix", ThreadId = "old" });
        await Refuse();
        legacy.Object("ActiveCriticCall")["IndexFingerprint"] = "unrecoverable";
        await Refuse();
        legacy.Remove("ActiveCriticCall");
        foreach (var role in new[] { "Reviewer", "Verifier", "Fixer" })
        {
            legacy["ActiveRoleCall"] = Node(new { Role = role, CallId = "old", ThreadId = "old" });
            await Refuse();
        }
        Assert.Equal("staged", f.Git("show", ":README.txt"));
        Assert.Equal("unfinished fixer work", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
        Assert.Equal("preserve", File.ReadAllText(Path.Join(f.Repo, "untracked")));
        Assert.Null(legacy.Object("ActiveRoleCall")["RepositoryRefs"]);
    }

    [Theory]
    [InlineData("Reviewer")]
    [InlineData("Critic")]
    [InlineData("Architect")]
    [InlineData("Fixer")]
    public async Task InterruptedRoleFinishesBeforeFurtherCriticismAndRejectsAnIncompatibleCheckpoint(string role)
    {
        using var f = new Fixture();
        bool analysis = role is "Reviewer" or "Critic";
        f.Configure(passes: 3, max: 1, critic: 1);
        f.Queue(Clean);
        var first = await f.Run(4);
        var path = first.Text("StatePath");
        var state = Runs.Read(path).AsObject();
        var repo = new Repository(f.Repo);
        const string id = "interrupted";
        var (stage, phase) = role switch
        {
            "Reviewer" => ("reviewing", "review"),
            "Critic" => ("clean_review", "critique"),
            "Architect" => ("planning", "advice"),
            _ => ("strategy_ready", "fix")
        };
        state["Stage"] = stage;
        state["ActiveRoleCall"] = Node(new
        {
            Role = role,
            Phase = phase,
            CallId = id,
            ThreadId = "pending-thread",
            Model = "gpt-6.2-sol",
            Thinking = "high",
            OperatorMessageIds = new JsonArray(),
            Before = state["Expected"],
            Backup = analysis ? repo.Backup(first.Text("RunRoot")) : null
        });
        var pointer = Path.Join(f.Home, "analysis-" + Runs.Id(repo.Root) + ".json");
        if (analysis)
        {
            if (role == "Reviewer") state["ReviewCycle"] = 2;
            Write(pointer, Node(new { Path = path, CallId = id }));
            f.Git("switch", "-qc", "temporary");
            File.WriteAllText(Path.Join(f.Repo, "README.txt"), "unwanted");
            f.Git("commit", "-qam", "temporary");
            f.Git("tag", "transient-tag");
            File.WriteAllText(Path.Join(f.Repo, "extra"), "unwanted");
            f.Git("add", "extra");
            f.Configure(passes: role == "Reviewer" ? 2 : 3, critic: 1);
            if (role == "Reviewer") f.Queue(Clean, Critic, Clean);
            else f.Queue(Critic, Clean, Critic, Clean);
        }
        else
        {
            f.Configure(critic: 1, attempts: 2);
            var finding = FindingLedger.Add(state.Object("Ledger"), "Repair", "Review comment", "review",
                state.Text("RunId"), 1, f.Head, "review", []);
            state["ActiveFindingIds"] = Node(new[] { finding });
            state["ActiveReviewText"] = "Fix the issue";
            state["ActiveFixAttempt"] = 1;
            state["CleanPasses"] = 0;
            if (role == "Fixer")
            {
                File.WriteAllText(Path.Join(f.Repo, "README.txt"), "unfinished");
                f.Queue(f.Repair(mutate: false), Reject, f.Repair(mutate: false), Accepted, Critic, Clean);
            }
            else
            {
                state.Array("Critiques").Add(Node(new
                {
                    CallId = "old",
                    CoveredReviewCount = 1,
                    StructuredResult = JsonNode.Parse(Node(Critic).Text("result"))
                }));
                f.Queue(AdviceWithoutOrder, f.Repair(), Accepted, Clean);
            }
        }
        var fingerprint = state.Text("ExecutionFingerprint");
        var old = Hash("old-tool");
        state["ExecutionFingerprint"] = old;
        Write(path, state);
        var before = repo.Snapshot();
        var count = f.Calls.Length;
        var failed = await f.Run(2);
        Assert.Contains("Incompatible checkpoint", failed.Text("Reason"));
        Assert.Equal(count, f.Calls.Length);
        repo.AssertUnchanged(before);
        if (role is "Reviewer" or "Fixer")
            state["ExecutionBinding"] = Hash(old + "\n" + state.Text("RunId"));
        else state["ExecutionFingerprint"] = fingerprint;
        Write(path, state);
        var result = await f.Run();
        f.Drained();
        Assert.Equal(path, result.Text("StatePath"));
        Assert.Equal("feature", repo.Branch);
        Assert.Empty(f.Git("tag"));
        Assert.False(File.Exists(pointer));
        Assert.True(repo.Clean);
        var calls = f.Calls.Skip(count).ToArray();
        if (role == "Reviewer") Assert.Equal("review", calls[0].Text("callKind"));
        else
        {
            Assert.Equal("resume", calls[0].Text("callKind"));
            Assert.Equal("pending-thread", calls[0].Text("resumeThreadId"));
        }
        if (role == "Architect") Assert.Contains("Recheck scope.", calls[0].Text("prompt"));
        if (role == "Fixer")
        {
            Assert.Equal("unfinished", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
            Assert.Equal(2, calls.TakeWhile(c => !IsCritic(c)).Count(c => c.Text("schemaPath").Contains("assessment")));
        }
        if (analysis)
        {
            Assert.Equal("before", File.ReadAllText(Path.Join(f.Repo, "README.txt")));
            Assert.False(File.Exists(Path.Join(f.Repo, "extra")));
        }
    }
}
