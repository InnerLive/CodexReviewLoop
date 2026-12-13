using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Xunit;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop.Tests;

public sealed class RoleContracts
{
    static string SourceRoot([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", ".."));
    static string Prompt(string name) =>
        File.ReadAllText(Path.Join(AppContext.BaseDirectory, "prompts", name + ".md")).ReplaceLineEndings("\n").TrimEnd();

    [Fact]
    public void PromptResourcesAreCompleteAndSeparateFromRuntimeSource()
    {
        string[] names = [
            "architect-assessment", "architect-completion", "architect-orientation", "architect",
            "architecture-context", "critic-feedback", "critic", "developer-analysis", "developer-architect",
            "developer-common", "developer-critic", "developer-fixer", "developer-host-gates", "developer-lessons-learned",
            "developer-review-classifier", "fixer", "fixer-external-worktree-change", "fixer-interrupted-attempt",
            "fixer-partial-recovery", "lessons-learned", "operator-message", "resume-interrupted-role",
            "review-classifier", "shell-command-hint", "technical-retry-fresh", "technical-retry-resume"
        ];
        var files = Directory.GetFiles(Path.Join(AppContext.BaseDirectory, "prompts"), "*.md");
        Assert.Equal(names.Order(StringComparer.Ordinal), files.Select(Path.GetFileNameWithoutExtension).Order(StringComparer.Ordinal));
        var sources = new[] { "Roles.cs", "CodexClient.cs", "Workflow.cs" }
            .Select(name => File.ReadAllText(Path.Join(SourceRoot(), "app", name)));
        var text = string.Join('\n', sources);
        foreach (var name in names)
        {
            var prompt = Prompt(name);
            Assert.NotEmpty(prompt);
            Assert.DoesNotContain(prompt, text);
        }
        Assert.DoesNotMatch("(?m)\"\"\"[ \\t]*\\r?$|@\"[^\"\\r\\n]*\\r?$", text);
    }

    [Fact]
    public void ExactDynamicPromptsStayStable()
    {
        Assert.Equal("""
            Plan a solution for current findings and necessary architecture work. Select
            existing or new work by stable ID; omission does not withdraw open work.

            Current findings:
            {{FINDINGS}}

            Repository scope:
            {{REPOSITORY_CONTEXT}}
            """.ReplaceLineEndings("\n"), Prompt("architect"));
        Assert.Equal("""
            Work on the current finding cluster.

            Context for a new finding or threadless recovery (`{}` when already established in this thread):
            {{CONTEXT}}

            New feedback:
            {{FEEDBACK}}
            """.ReplaceLineEndings("\n"), Prompt("fixer"));
        Assert.Equal("""
            Inspect the current repository state and assess the latest Fixer result.
            Assess selected architecture work explicitly: accept it only with evidence, or
            withdraw it with a concrete reason. Omitted work stays open. Identify additional
            necessary work when inspection exposes it. Judge whether the overall goal is
            fulfilled; passing tests or fixing the current findings alone does not prove it.

            Recovery context (`{}` when the findings, repository context, and advice are already established in this thread):
            {{CONTEXT}}

            Fixer result and targeted-test evidence:
            {{FIXER_RESULT}}
            """.ReplaceLineEndings("\n"), Prompt("architect-assessment"));
        Assert.Equal("""
            Role:
            You classify the result of a completed Codex code review.

            Goal:
            Decide whether the review reports at least one finding.

            Review output:
            {{REVIEW_OUTPUT}}

            Result:
            Return the decision in the supplied structured format.
            """.ReplaceLineEndings("\n"), Prompt("review-classifier"));
    }

    [Fact]
    public void OnlyOriginalPlaceholdersAreExpandedAndMissingNamesAreReported()
    {
        const string context = "Context contains {{DIFF}} and {{ROOT}}.";
        const string result = "Generated code contains {{heading}}.";
        var text = Engine.Prompt("architect-assessment", ("CONTEXT", context), ("FIXER_RESULT", result));
        Assert.Contains(context, text);
        Assert.Contains(result, text);
        var exception = Assert.Throws<InvalidDataException>(() => Engine.Prompt("architect-assessment", ("CONTEXT", context)));
        Assert.Contains("Missing", exception.Message);
        Assert.Contains("FIXER_RESULT", exception.Message);
    }

    [Fact]
    public void FreeRoleTasksKeepWorkflowAndApprovalPolicyOutOfDynamicInstructions()
    {
        foreach (var name in new[] { "architect", "architect-assessment", "fixer" })
        {
            var prompt = Prompt(name);
            Assert.DoesNotMatch("(?i)approval role|veto role|majority decision|mandatory redesign", prompt);
            Assert.DoesNotMatch("(?im)^Role:|^Workflow:|^Result:|orchestrator runs tests and host gates", prompt);
        }
        Assert.DoesNotContain("targetedTest.executable", Prompt("fixer"));
        ContainsAll(Prompt("architect-assessment"), "Fixer result and targeted-test evidence", "Inspect the current repository state");
        ContainsAll(Prompt("architect-orientation"), "intended outcome in goal.statement", "not current defects, repair",
            "in orders; put implementation judgments in assessments");
        ContainsAll(Prompt("architecture-context"), "original assignment, including its exceptions and non-goals, is authoritative",
            "Current findings still require independent evaluation");
    }

    static void ContainsAll(string text, params string[] expected)
    {
        foreach (var value in expected) Assert.Contains(value, text, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void RetrospectiveIsSelfContainedAndReadOnly()
    {
        var text = Prompt("lessons-learned");
        ContainsAll(text, "Do not modify files, the worktree, the index, Git refs, or repository state",
            ".agents/skills/<skill-name>/SKILL.md", "Do not rely on any plugin, installed skill, network access",
            "Keep AGENTS.md small and practical", "definition of done", "{{LOOP_COMMITS}}", "{{RUN_RETROSPECTIVE}}",
            "materially different future tasks and branches", "task-specific architecture, product concepts, class and file inventories",
            "add`, `update`, `consolidate`, or `delete`");
        Assert.Matches("diagnosis.+does not justify a cross-repository guidance change", text);
    }

    [Fact]
    public void RepositoryGuidanceFitsTheContextBudget()
    {
        var file = Path.Join(SourceRoot(), "AGENTS.md");
        Assert.True(new FileInfo(file).Length < 16384);
        var text = File.ReadAllText(file);
        foreach (var section in new[] { "Repository layout", "Development commands", "Engineering conventions", "Code Review Rules", "Definition of done" })
            Assert.Contains("## " + section, text);
    }

    [Fact]
    public void ActiveImplementationUsesOnlyTheCliAndHasNoLegacyOrRepositorySpecificPolicies()
    {
        var root = SourceRoot();
        var paths = new[] { "app", "src" }.SelectMany(dir => Directory.GetFiles(Path.Join(root, dir), "*.cs"))
            .Concat(Directory.GetFiles(Path.Join(root, "app", "www")))
            .Concat(Directory.GetFiles(Path.Join(root, "prompts"), "*.md"))
            .Concat(Directory.GetFiles(Path.Join(root, "schemas"), "*.json"));
        var source = string.Join('\n', paths.Select(File.ReadAllText));
        Assert.Contains("CodexClient.Invoke", source);
        Assert.DoesNotMatch(@"(?i)Invoke-WebRequest|Invoke-RestMethod|/v1/responses|HttpClient|WebRequest|api\.openai\.com", source);
        Assert.DoesNotContain("OPENAI_API_KEY", source, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotMatch(@"(?i)ArchitectureAutoApplyAll|InteractiveArchitectureGate|ArchitectureHotspot|\bPKonf\b", source);
        Assert.DoesNotMatch(@"(?i)ModelOwnedTestCommand|command-policy violation|Assert[-\w]*FixScope|outside the active finding paths", source);
    }

    [Theory]
    [InlineData("Review comment:\n\n- [P2] Normalize the value — C:\\repo\\src\\A.cs:10-12\n  The current value is unstable.", "finding")]
    [InlineData("Full review comments:\n\n- [P1] Preserve the cache key — C:\\repo\\src\\A.cs:20-22\n  The key changes unexpectedly.\n- [P2] Validate the fallback — C:\\repo\\src\\B.cs:30-31\n  The fallback accepts invalid state.", "finding")]
    [InlineData("Findings:\nThe cache invalidation should be fixed before merge.", "finding")]
    [InlineData("No findings.", "clean")]
    [InlineData("I did not identify any clear, actionable correctness issues.", "clean")]
    [InlineData("Keine umsetzbaren Regressionen gefunden.", "clean")]
    [InlineData("", "invalid")]
    [InlineData("Reviewer failed to output a response.", "invalid")]
    [InlineData("No findings were seen in the documentation.\n\nReview comment:\n\n- [P1] Preserve the transaction — C:\\repo\\src\\Store.cs:40-42\n  The transaction is committed too early.", "finding")]
    [InlineData("The patch appears internally consistent with the surrounding implementation.", "ambiguous")]
    public void NativeReviewClassifiesFindingsBeforeCleanLanguage(string text, string expected) =>
        Assert.Equal(expected, NativeReview.Classify(text).Classification);

    [Fact]
    public void ClassifierSchemaIsClosedOverVersionAndBooleanDecision()
    {
        var schema = Runs.Read(Path.Join(AppContext.BaseDirectory, "schemas", "review-classification-v1.schema.json"));
        string[] expected = ["hasFindings", "schemaVersion"];
        Assert.Equal(expected, schema.Object("properties").Select(p => p.Key).Order(StringComparer.Ordinal));
        Assert.Equal(expected, schema.Strings("required").Order(StringComparer.Ordinal));
        Assert.Equal("boolean", schema["properties"]!["hasFindings"].Text("type"));
        Assert.False(schema["additionalProperties"]!.GetValue<bool>());
    }

    const string Assignment = "Support expressions.\nLegacy compatibility is not required; retain Umlauts: äöü.";
    const string Guidance = "Prüfe A29 gemäß Paketkarte.";

    static JsonObject SharedState() => Node(new
    {
        TaskContext = Assignment,
        ActiveWorkIds = new[] { "W-1" },
        Critiques = Array.Empty<object>(),
        RetainedCandidate = new { Snapshot = new { Refs = new string('x', 50000) + "DO_NOT_SERIALIZE" } },
        ArchitectWork = new
        {
            Goal = new { statement = "CURRENT_GOAL", sources = new[] { "GOAL_SOURCE" }, uncertainties = new[] { "GOAL_UNCERTAINTY" } },
            Orders = new[] {
                new {id = "W-1", status = "open", objective = "CURRENT_OBJECTIVE", doneWhen = "CURRENT_DONE", rationale = "PRIVATE_TECHNICAL_EVIDENCE"},
                new {id = "W-2", status = "open", objective = "OTHER_OBJECTIVE", doneWhen = "OTHER_DONE", rationale = "PRIVATE_TECHNICAL_EVIDENCE"},
                new {id = "W-3", status = "accepted", objective = "CLOSED_OBJECTIVE", doneWhen = "CLOSED_DONE", rationale = "PRIVATE_TECHNICAL_EVIDENCE"}
            }
        }
    }).AsObject();

    [Fact]
    public void StructuredRolesStateTheHandoffsAndKeepIndependentJudgment()
    {
        var state = SharedState();
        string Instructions(string role)
        {
            var text = Engine.Instructions(role, state, Guidance, [], []);
            ContainsAll(text, "orchestrator is deterministic C# code", "does not interpret prose as instructions",
                "structured result fields");
            return text;
        }
        ContainsAll(Instructions("Architect"), "not by whether it follows the earlier advice", "A better deviation may be accepted",
            "coherence and integrity", "evidenced goal, correctness, security and maintainability", "read-only work",
            "leave files, index and Git refs unchanged", "passing tests do not substitute for inspecting the actual result",
            "independent assessment controls acceptance", "orchestrator runs authoritative tests and gates and owns commits",
            "Close work explicitly with evidence", "withdraw unnecessary work with a reason", "concise solution-oriented commit subject",
            "repository's established language", "On rejection, leave the commit proposal empty");
        ContainsAll(Instructions("Fixer"), "Fixer for the current findings", "Use your judgment to improve the repository",
            "advice, not a requirement to follow a prescribed plan", "preserve correct existing or partial work",
            "owns worktree edits but not commits or Git refs", "targetedTest fields are the interface",
            "targetedTest.executable is the program started by the orchestrator",
            "Project, script, test, and filter values belong in targetedTest.arguments");
        ContainsAll(Instructions("ReviewClassifier"), "hasFindings field is the classification consumed by the orchestrator");
        ContainsAll(Instructions("LessonsLearned"), "changes array is the only part of the retrospective",
            "complete diagnosis remains evidence for Architect advice and assessment");
    }

    static string NativeInstructions(JsonObject call)
    {
        var args = call.Strings("arguments");
        Assert.Empty(call.Text("prompt"));
        Assert.Empty(call.Text("schemaPath"));
        Assert.Equal("review", call.Text("callKind"));
        Assert.Equal(["review", "--base", "main"], args[^3..]);
        foreach (var option in new[] { "-o", "--json", "--output-schema", "resume" }) Assert.DoesNotContain(option, args);
        var value = Assert.Single(args, arg => arg.StartsWith("developer_instructions="));
        return JsonSerializer.Deserialize<string>(value.Split('=', 2)[1])!;
    }

    [Fact]
    public void RealProcessesReceiveSharedContextExactlyOnceExceptTheClassifier()
    {
        using var fixture = new Fixture();
        var state = SharedState();
        var log = "CODEX_REVIEW_LOOP_FAKE_LOG";
        var plans = "CODEX_REVIEW_LOOP_FAKE_INVOCATION_SEQUENCE";
        var old = Environment.GetEnvironmentVariables().Keys.Cast<string>().Where(k => k.StartsWith("CODEX_REVIEW_LOOP_FAKE_"))
            .ToDictionary(k => k, Environment.GetEnvironmentVariable);
        try
        {
            foreach (var key in old.Keys) Environment.SetEnvironmentVariable(key, null);
            Environment.SetEnvironmentVariable(log, fixture.Log);
            Environment.SetEnvironmentVariable(plans, fixture.Plan);
            foreach (var role in new[] { "Reviewer", "Architect", "Fixer", "Critic", "LessonsLearned", "ReviewClassifier" })
            {
                bool native = role == "Reviewer";
                var instructions = Engine.Instructions(role, state, Guidance, [], []);
                foreach (var mode in native ? new[] { "Review", "Review" } : ["Exec", "Resume"])
                {
                    var advice = """{"schemaVersion":"2.0","summary":"Inspect","approach":"Check","steps":[],"considerations":[]}""";
                    fixture.Queue(new { threadId = "fake-thread-123", result = native ? "No actionable findings." : advice });
                    var request = new CodexRequest(role, fixture.Repo, "fake", "high", native ? "" : instructions + "\n\nCurrent work.",
                        fixture.FileAt("logs"), Mode: mode, ThreadId: mode == "Resume" ? "fake-thread-123" : "",
                        DeveloperInstructions: native ? instructions : "", ReviewBase: native ? "main" : "", CodexPath: Fixture.Fake,
                        SchemaPath: role == "Architect" ? Path.Join(AppContext.BaseDirectory, "schemas", "architecture-advice-v2.schema.json") : "");
                    var result = CodexClient.Invoke(request);
                    Assert.True(result.Success, result.FailureReason);
                    if (!native) Assert.Equal("fake-thread-123", result.ThreadId);
                    if (role == "Architect") Assert.Equal("Inspect", result.StructuredResult.Text("summary"));
                    var call = fixture.Calls[^1];
                    var text = native ? NativeInstructions(call) : call.Text("prompt");
                    Assert.Single(Regex.Matches(text, Regex.Escape(Prompt("shell-command-hint"))));
                    Assert.DoesNotContain("{{SHELL_COMMAND_HINT}}", text);
                    if (native) Assert.Contains(Guidance, text);
                    else
                    {
                        Assert.DoesNotContain(call.Strings("arguments"), arg => arg.StartsWith("developer_instructions="));
                        Assert.Contains("into files to evade command-length limits", text);
                    }
                    if (role == "ReviewClassifier")
                    {
                        Assert.DoesNotMatch("CURRENT_GOAL|Legacy compatibility|GOAL_SOURCE|GOAL_UNCERTAINTY|taskContext", text);
                        continue;
                    }
                    var payload = Assert.Single(text.Split('\n'), line => line.StartsWith("{\"taskContext\":"));
                    Assert.Equal(Assignment, JsonNode.Parse(payload).Text("taskContext"));
                    foreach (var token in new[] { "CURRENT_GOAL", "GOAL_SOURCE", "GOAL_UNCERTAINTY", "CURRENT_OBJECTIVE", "CURRENT_DONE" })
                        Assert.Single(Regex.Matches(text, token));
                    Assert.DoesNotMatch("DO_NOT_SERIALIZE|PRIVATE_TECHNICAL_EVIDENCE|RetainedCandidate|outcomeEvidence|Refs|CLOSED_OBJECTIVE", text);
                    Assert.Equal(role != "Fixer", text.Contains("OTHER_OBJECTIVE"));
                    Assert.Equal(role != "Fixer", text.Contains("OTHER_DONE"));
                }
            }
            Assert.Equal(12, fixture.Calls.Length);
            Assert.Equal(5, fixture.Calls.Count(c => c.Text("callKind") == "resume"));
        }
        finally
        {
            Environment.SetEnvironmentVariable(log, null);
            Environment.SetEnvironmentVariable(plans, null);
            foreach (var (key, value) in old) Environment.SetEnvironmentVariable(key, value);
        }
    }

    [Fact]
    public async Task ArchitectAndFixerResumeWithFreshFindingsAndNativeReviewReplaysNoCalls()
    {
        using var fixture = new Fixture();
        File.AppendAllText(fixture.Profile, """

            [Roles.Reviewer]
            Model = 'fake'
            Thinking = 'low'
            Sandbox = 'read-only'
            [Roles.Fixer]
            Model = 'fake'
            Thinking = 'high'
            Sandbox = 'workspace-write'
            """);
        File.WriteAllText(Path.Join(fixture.Repo, "branch.txt"), "example");
        fixture.Git("add", "branch.txt");
        fixture.Git("commit", "-qm", "inspect-branch-history");
        var accept = new { result = """{"schemaVersion":"2.0","accept":true,"summary":"Accepted","feedback":[],"commitMessage":{"subject":"Repair","rationale":"Required","changes":["Update implementation"]},"newOrders":[],"workOutcomes":[],"goalComplete":true}""" };
        fixture.Queue(new { phase = "orientation", threadId = "architect-thread" },
            new { result = "- [P1] first-current-finding at README.txt:1" }, new { }, fixture.Repair(), accept,
            new { result = "- [P2] second-current-finding at README.txt:1" }, new { }, fixture.Repair(text: "repaired"), accept,
            new { result = "No actionable findings." });
        var result = await fixture.Run(0, "--task-context", Assignment, "--reviewer-instructions", Guidance);
        fixture.Drained();
        var calls = fixture.Calls;
        var state = Runs.Read(result.Text("StatePath"));
        Assert.Equal("architect-thread", state["Sessions"].Text("Architect"));
        Assert.False(state.Object("Sessions").ContainsKey("Reviewer"));
        Assert.False(state.Object("Sessions").ContainsKey("Verifier"));
        Assert.All(calls, c =>
        {
            Assert.Contains("--yolo", c.Strings("arguments"));
            Assert.DoesNotContain("--sandbox", c.Strings("arguments"));
        });
        var architects = calls.Where(c => c.Text("schemaPath").Contains("architecture-")).ToArray();
        Assert.Equal(["exec", "resume", "resume", "resume", "resume"], architects.Select(c => c.Text("callKind")));
        ContainsAll(architects[0].Text("prompt"), "inspect-branch-history", "branch.txt");
        foreach (var call in architects.Skip(1))
        {
            Assert.Equal("architect-thread", call.Text("resumeThreadId"));
            ContainsAll(call.Text("prompt"), "coherence and integrity", "independent assessment controls acceptance");
        }
        ContainsAll(architects[1].Text("prompt"), "first-current-finding", "changedPaths", "branch.txt");
        var delta = architects[3].Text("prompt");
        ContainsAll(delta, "second-current-finding", "changedPaths", "added.txt");
        Assert.DoesNotMatch("Additional history|first-current-finding|inspect-branch-history", delta);
        var fixers = calls.Where(c => c.Text("schemaPath").Contains("fixer-result")).ToArray();
        Assert.Equal(["exec", "resume"], fixers.Select(c => c.Text("callKind")));
        foreach (var call in fixers)
            ContainsAll(call.Text("prompt"), "Fixer for the current findings", "preserve correct existing or partial work", "targetedTest.executable");
        var reviews = calls.Where(c => c.Text("callKind") == "review").ToArray();
        Assert.Equal(3, reviews.Length);
        foreach (var review in reviews) ContainsAll(NativeInstructions(review), Guidance, "Legacy compatibility is not required");
        Assert.Equal("No actionable findings.", state["LastReview"].Text("FinalMessage"));
        var replay = await fixture.Run(0, "--reviewer-instructions", Guidance);
        Assert.Equal(result.Text("StatePath"), replay.Text("StatePath"));
        Assert.Equal(calls.Length, fixture.Calls.Length);
        Assert.Equal("No actionable findings.", Runs.Read(replay.Text("StatePath"))["LastReview"].Text("FinalMessage"));
    }

    [Fact]
    public async Task CorruptPreparedNativeReviewNeverAdvancesCleanPassesOrConsumesAnotherCall()
    {
        using var fixture = new Fixture();
        const string failure = "Reviewer failed to output a response.";
        fixture.Queue(new { result = failure });
        var path = (await fixture.Run(2)).Text("StatePath");
        var state = Runs.Read(path);
        var calls = state.Array("RoleCalls");
        var review = calls[^1]!.AsObject();
        calls.RemoveAt(calls.Count - 1);
        Assert.Equal("Reviewer", review.Text("Role"));
        review["Success"] = true;
        review["FailureKind"] = "none";
        state["PreparedRoleResult"] = review;
        state["Status"] = "running";
        var count = fixture.Calls.Length;
        foreach (var corrupt in new JsonNode?[] { null, new JsonObject(), "", failure })
        {
            review["FinalMessage"] = corrupt;
            Write(path, state);
            var result = await fixture.Run(2);
            Assert.Contains("Prepared native review result is invalid", result.Text("Reason"));
            Assert.Equal(0, result.Number("CleanPasses"));
            Assert.NotNull(Runs.Read(path)["PreparedRoleResult"]);
            Assert.Equal(count, fixture.Calls.Length);
        }

        review["FinalMessage"] = "No actionable findings.";
        Write(path, state);
        Assert.Equal(1, (await fixture.Run()).Number("CleanPasses"));
        Assert.Null(Runs.Read(path)["PreparedRoleResult"]);
        var completion = Assert.Single(fixture.Calls.Skip(count));
        Assert.EndsWith("architecture-assessment-v2.schema.json", completion.Text("schemaPath"));
    }

    [Fact]
    public async Task ThreadlessAssessmentUsesWorktreePathsInsteadOfInliningLargePatches()
    {
        using var fixture = new Fixture();
        fixture.Configure(max: 1);
        fixture.Queue(new { phase = "orientation", emitThread = false },
            new { result = "- [P1] large patch finding" },
            new { emitThread = false, result = """{"schemaVersion":"3.0","summary":"Inspect","approach":"Review the current worktree.","steps":[],"considerations":[],"orders":[],"selectedWorkIds":[]}""" },
            new
            {
                result = """{"schemaVersion":"3.0","summary":"Changed the implementation.","targetedTest":{"available":false,"executable":"","arguments":[]}}""",
                mutations = new[] { new { path = "oversized.txt", content = new string('x', 121000) } }
            }, Fixture.Reject);
        var result = await fixture.Run(4);
        var assessment = Assert.Single(fixture.Calls, c => c.Text("schemaPath").Contains("architecture-assessment"));
        Assert.Equal("exec", assessment.Text("callKind"));
        var prompt = assessment.Text("prompt");
        ContainsAll(prompt, "large patch finding", "Review the current worktree", "Changed the implementation",
            "\"repositoryContext\"", "\"reviewBase\"", "\"changedPaths\"", "oversized.txt");
        Assert.DoesNotContain(new string('x', 1000), prompt);
        Assert.Equal(121000, new FileInfo(Path.Join(fixture.Repo, "oversized.txt")).Length);
        var state = Runs.Read(result.Text("StatePath"));
        Assert.False(state["Assessment"].Flag("accept"));
        Assert.Equal("Recheck", state["Assessment"].Text("summary"));
    }
}
