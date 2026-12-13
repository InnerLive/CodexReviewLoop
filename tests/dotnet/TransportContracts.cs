using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace ReviewLoop.Tests;

public sealed class TransportContracts
{
    static string Schema(string name) => Path.Combine(AppContext.BaseDirectory, "schemas", name + ".schema.json");
    static CodexRequest Request => new("Architect", AppContext.BaseDirectory, "selected-model", "MAX", "task", AppContext.BaseDirectory);

    [Theory]
    [InlineData("standard", "default", false)]
    [InlineData("fast", "fast", true)]
    public void ExecAndResumeSpecifyCompleteConfiguration(string speed, string tier, bool fast)
    {
        foreach (var mode in new[] { "Exec", "Resume" })
        {
            var request = Request with { Mode = mode, ThreadId = "thread-7", Speed = speed, SchemaPath = Schema("architecture-advice-v3") };
            var args = CodexClient.Arguments(request, Path.Combine(request.LogRoot, "answer.json"));
            Assert.Equal(["exec", "--json", "--ignore-user-config", "--ignore-rules", "--yolo", "-C", ".", "-m", "selected-model"], args[..9]);
            Assert.Contains("model_reasoning_effort='max'", args);
            Assert.Contains($"service_tier='{tier}'", args);
            Assert.Equal(fast, args.Contains("fast_mode"));
            Assert.Equal(fast, args.Contains("--enable"));
            Assert.DoesNotContain("--sandbox", args);
            Assert.Contains("--output-schema", args);
            Assert.Equal(request.SchemaPath, Path.GetFullPath(args[Array.IndexOf(args, "--output-schema") + 1], request.LogRoot));
            Assert.Equal("answer.json", args[Array.IndexOf(args, "-o") + 1]);
            if (mode == "Resume") Assert.Equal(["resume", "thread-7", "-"], args[^3..]);
            else { Assert.DoesNotContain("resume", args); Assert.Equal("-", args[^1]); }
        }
        Assert.Throws<ArgumentException>(() => CodexClient.Arguments(Request with { Mode = "Resume" }));
        Assert.Throws<ArgumentException>(() => CodexClient.Arguments(Request with { Speed = "premium" }));
    }

    [Fact]
    public void NativeReviewPreservesUnicodeAndUsesOnlyGlobalOptionsAndBase()
    {
        const string guidance = "Check \"quoted\" paths.\nPrüfe Nebenläufigkeit: 你好";
        var request = Request with { Role = "Reviewer", Mode = "Review", Prompt = "", ReviewBase = "origin/main", DeveloperInstructions = guidance };
        var args = CodexClient.Arguments(request, "ignored");
        Assert.Equal("--yolo", args[0]);
        Assert.Equal(["review", "--base", "origin/main"], args[^3..]);
        Assert.Contains("review_model=\"selected-model\"", args);
        var instruction = Assert.Single(args, x => x.StartsWith("developer_instructions="));
        Assert.Equal(guidance, JsonSerializer.Deserialize<string>(instruction.Split('=', 2)[1]));
        Assert.Contains("你好", instruction);
        foreach (var option in new[] { "exec", "--json", "--output-schema", "-o", "-", "resume" })
            Assert.DoesNotContain(option, args);
        Assert.Throws<ArgumentException>(() => CodexClient.Arguments(request with { Prompt = "extra" }));
        Assert.Throws<ArgumentException>(() => CodexClient.Arguments(request with { SchemaPath = Schema("critic-v2") }));
        Assert.Throws<ArgumentException>(() => CodexClient.Arguments(request with { ReviewBase = "" }));
    }

    [Fact]
    public void ModelProcessesDropHelperPrograms()
    {
        var info = CodexClient.Launcher("codex", ["exec"]);
        foreach (var key in new[] { "RIPGREP_CONFIG_PATH", "GIT_EXTERNAL_DIFF", "GIT_PAGER", "PAGER",
            "GIT_EDITOR", "GIT_SEQUENCE_EDITOR", "GIT_ASKPASS", "SSH_ASKPASS" }) Assert.False(info.Environment.ContainsKey(key));
        Assert.False(info.UseShellExecute);
        Assert.True(info.CreateNoWindow && info.RedirectStandardInput && info.RedirectStandardError && info.RedirectStandardOutput);
        Assert.Empty(info.StandardInputEncoding!.GetPreamble());
        Assert.Throws<FileNotFoundException>(() => CodexClient.Resolve(Path.Join(AppContext.BaseDirectory, "missing-launcher")));
    }

    [Fact]
    public void WindowsLengthIncludesQuotesAndTrailingBackslashes()
    {
        if (!OperatingSystem.IsWindows()) return;
        var start = new ProcessStartInfo("x");
        start.ArgumentList.Add(new string('f', 32762));
        ProcessRunner.CheckCommandLine(start);
        start.ArgumentList[0] += "x";
        Assert.Contains("32768 UTF-16", Assert.Throws<InvalidOperationException>(() => ProcessRunner.CheckCommandLine(start)).Message);
        start.ArgumentList.Clear();
        start.ArgumentList.Add(" " + new string('\\', 17000));
        Assert.Throws<InvalidOperationException>(() => ProcessRunner.CheckCommandLine(start));
        start.ArgumentList.Clear();
        foreach (var arg in new[] { "", "simple", "a b", "你好😀", "quoted\"value", "trail slash\\", "slash\\\\\"quote" })
            start.ArgumentList.Add(arg);
        // Use the runtime's quoting as an independent oracle for this boundary.
        var build = typeof(ProcessStartInfo).GetMethod("BuildArguments",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!;
        var args = (string)build.Invoke(start, null)!;
        start.ArgumentList.Add(new string('f', 32767 - 6 - args.Length));
        ProcessRunner.CheckCommandLine(start);
        start.ArgumentList[^1] += "x";
        Assert.Contains("32768 UTF-16", Assert.Throws<InvalidOperationException>(() => ProcessRunner.CheckCommandLine(start)).Message);
    }

    [Theory]
    [InlineData(0, "timeout", "none", false)]
    [InlineData(124, "", "timeout", true)]
    [InlineData(1, "fast mode is unavailable", "fast_unavailable", false)]
    [InlineData(1, "authentication failed", "authentication", false)]
    [InlineData(1, "connection reset", "transient", true)]
    [InlineData(1, "503", "transient", true)]
    [InlineData(17, "bad invocation", "cli_error", false)]
    public void TechnicalFailuresPreserveTierAndBoundedBackoff(int exit, string message, string kind, bool retry)
    {
        Assert.Equal(kind, CodexClient.FailureKind(exit, message));
        Assert.Equal(retry, CodexClient.Retryable(kind));
        Assert.Equal([2, 4, 8, 8, 8], Enumerable.Range(1, 5).Select(CodexClient.RetryDelay));
    }

    [Theory]
    [InlineData("compact", false, false)]
    [InlineData("balanced", true, false)]
    [InlineData("detailed", true, true)]
    public void ExploratoryFailuresRemainAdvisoryAndReasoningRemainsPrivate(string mode, bool commands, bool detail)
    {
        List<string> logs = [];
        var activity = new ProcessEvents(Request with { OutputMode = mode, Status = logs.Add });
        string[] lines = [
            """{"type":"item.started","item":{"type":"command_execution","command":"tool"}}""",
            """{"type":"item.completed","item":{"type":"command_execution","command":"tool","exit_code":7,"aggregated_output":"failure"}}""",
            """{"type":"item.completed","item":{"type":"command_execution","command":"tool","exit_code":1,"status":"declined"}}""",
            """{"type":"item.completed","item":{"type":"command_execution","command":"\"C:\\Tools\\pwsh.exe\" -Command \"rg -n needle\"","exit_code":1,"aggregated_output":""}}""",
            """{"type":"item.completed","item":{"type":"command_execution","exit_code":0,"aggregated_output":"This content was flagged for possible cybersecurity risk."}}""",
            """{"type":"item.completed","item":{"type":"reasoning","text":"private-text"}}""",
            """{"type":"error","message":"authorization:secret-text","authorization":"secret-text","nested":{"access_token":"secret-text"}}""",
            """{"type":"error","message":"Skill descriptions were shortened to fit a limit."}""",
            """{"type":"error","message":"in-process app-server event stream lagged; dropped 3 events"}"""
        ];
        foreach (var line in lines)
        {
            var output = activity.Output(line);
            Assert.NotNull(JsonNode.Parse(output));
            Assert.DoesNotContain("secret-text", output);
            Assert.DoesNotContain("private-text", output);
        }
        activity.Output("not-json");
        Assert.Equal(1, activity.DeclinedCommandCount);
        Assert.Equal(1, activity.FailedCommandCount);
        Assert.Equal(1, activity.AdvisoryErrorCount);
        Assert.Equal(1, activity.EventStreamLossCount);
        Assert.Equal(1, activity.MalformedEventCount);
        Assert.Equal(0, activity.TurnFailedCount);
        Assert.Empty(activity.SafetyError);
        var shown = string.Join('\n', logs);
        Assert.Equal(commands, shown.Contains("Agent command failed; role continues"));
        Assert.Equal(commands, shown.Contains("declined by Codex policy"));
        Assert.Equal(detail, shown.Contains("search returned no results"));
        Assert.Equal(detail, shown.Contains("shortened to fit"));
        Assert.Contains("dropped 3 events", shown);
        Assert.DoesNotContain("secret-text", shown);
        Assert.DoesNotContain("private-text", shown);
    }

    [Fact]
    public void ExcerptsKeepBothEndsAndLimitLongLines()
    {
        var excerpt = ProcessEvents.Excerpt(string.Join('\n', Enumerable.Range(0, 40).Select(i => i + new string('x', 500)))).ToArray();
        Assert.Equal(9, excerpt.Length);
        Assert.StartsWith("0x", excerpt[0]);
        Assert.Contains("32 line(s) omitted", excerpt[4]);
        Assert.StartsWith("39x", excerpt[^1]);
        Assert.All(excerpt, line => Assert.True(line.Length <= 221));
    }

    [Theory]
    [InlineData("architecture-advice-v2", true, """
        {"schemaVersion":"2.0","summary":"Any approach.","approach":"Replace the subsystem if useful.","steps":[],
        "considerations":[]}
        """)]
    [InlineData("fixer-result-v3", true, """
        {"schemaVersion":"3.0","summary":"Done.","targetedTest":{"available":false,"executable":"",
        "arguments":[]}}
        """)]
    [InlineData("fixer-result-v3", true, """
        {"schemaVersion":"3.0","summary":"Done.","targetedTest":{"available":true,"executable":"dotnet","arguments":["test",
        "tests/Project.Tests.csproj"]}}
        """)]
    [InlineData("fixer-result-v3", false, """
        {"schemaVersion":"3.0","summary":"Ambiguous.","targetedTest":{"available":true,"filePath":"tests/Project.Tests.csproj",
        "arguments":[]}}
        """)]
    [InlineData("architecture-assessment-v1", true, """
        {"schemaVersion":"1.0","accept":true,"summary":"Accepted.","feedback":[],"commitMessage":{"subject":"Fix the defect",
        "rationale":"Keep the result correct.","changes":["Update the implementation."]}}
        """)]
    [InlineData("architecture-assessment-v1", true, """
        {"schemaVersion":"1.0","accept":false,"summary":"Continue.","feedback":[],"commitMessage":{"subject":"","rationale":"",
        "changes":[]}}
        """)]
    [InlineData("architecture-assessment-v1", false, """
        {"schemaVersion":"1.0","accept":true,"summary":"Accepted.","feedback":[],"commitMessage":{"subject":"Fix the defect",
        "rationale":"Keep the result correct."}}
        """)]
    [InlineData("lessons-learned-v2", true, """
        {"schemaVersion":"2.0","summary":"Improve the reusable guidance set.",
        "diagnosis":{"summary":"Serial findings exposed one reusable gap.",
        "causes":[{"title":"The invariant was discovered incrementally","category":"repository_guidance",
        "explanation":"Existing guidance did not make the decision boundary actionable.",
        "evidence":["cycles 2 and 3 found sibling defects"]},{"title":"Fresh reviews broadened the inspection",
        "category":"review_loop_process","explanation":"A later review found a sibling after a clean result.",
        "evidence":["cycles 4 and 5 shared a HEAD"]},{"title":"The patch grew during correction","category":"change_scope",
        "explanation":"Corrections expanded the reviewed surface.","evidence":["loopGrowth added two files"]}],
        "guidanceAssessment":[{"target":"AGENTS.md","assessment":"ineffective",
        "explanation":"The rule existed but was not actionable at the decision point.",
        "evidence":["the same class of issue recurred"]}]},"changes":[{"title":"Add a durable boundary","action":"add",
        "surface":"agents_md","targets":["AGENTS.md"],"outcome":"Make the reusable invariant actionable.",
        "rationale":"Different changes cross the same boundary.","futureUse":"Applies to future parser and persistence work.",
        "evidence":["cycles 2 and 3"]},{"title":"Repair an existing workflow","action":"update","surface":"repository_skill",
        "targets":[".agents/skills/validate/SKILL.md"],"outcome":"Move the check to the decision point.",
        "rationale":"The existing procedure was too late.","futureUse":"Applies whenever the workflow runs.",
        "evidence":["cycle 3"]},{"title":"Merge overlapping rules","action":"consolidate","surface":"agents_md",
        "targets":["AGENTS.md","src/AGENTS.md"],"outcome":"Keep one authoritative rule.","rationale":"Two rules competed.",
        "futureUse":"Reduces ambiguity for all source changes.","evidence":["guidance assessment"]},
        {"title":"Remove obsolete workflow detail","action":"delete","surface":"repository_skill",
        "targets":[".agents/skills/validate/references/obsolete.md"],"outcome":"Remove misleading detail.",
        "rationale":"The procedure no longer exists.","futureUse":"Prevents future branches following stale steps.",
        "evidence":["current skill inspection"]}]}
        """)]
    [InlineData("lessons-learned-v2", true, """
        {"schemaVersion":"2.0","summary":"Diagnosis only.","diagnosis":{"summary":"The cause belongs to the review process.",
        "causes":[{"title":"Review breadth changed","category":"review_loop_process",
        "explanation":"Later inspection found more.","evidence":["same HEAD"]}],"guidanceAssessment":[]},
        "changes":[]}
        """)]
    [InlineData("lessons-learned-v2", false, """
        {"schemaVersion":"2.0","summary":"Bad action.","diagnosis":{"summary":"x","causes":[],"guidanceAssessment":[]},
        "changes":[{"title":"Bad","action":"replace","surface":"agents_md","targets":["AGENTS.md"],"outcome":"x","rationale":"x",
        "futureUse":"x","evidence":[]}]}
        """)]
    [InlineData("lessons-learned-v2", false, """
        {"schemaVersion":"2.0","summary":"Bad surface.","diagnosis":{"summary":"x","causes":[],"guidanceAssessment":[]},
        "changes":[{"title":"Bad","action":"add","surface":"plugin","targets":["AGENTS.md"],"outcome":"x","rationale":"x",
        "futureUse":"x","evidence":[]}]}
        """)]
    [InlineData("lessons-learned-v2", false, """
        {"schemaVersion":"2.0","summary":"Incomplete.","diagnosis":{"summary":"x","causes":[],"guidanceAssessment":[]},
        "changes":[{"title":"Bad","action":"add","surface":"agents_md","targets":["AGENTS.md"],"outcome":"x","rationale":"x",
        "evidence":[]}]}
        """)]
    public void SchemaExamplesCoverTargetedTestsCommitMessagesAndGuidanceChanges(string name, bool valid, string json)
    {
        var value = JsonNode.Parse(json)!.AsObject();
        if (valid) CodexClient.Validate(value, Schema(name));
        else Assert.Throws<InvalidDataException>(() => CodexClient.Validate(value, Schema(name)));
    }

    [Fact]
    public void EveryClosedRoleSchemaAcceptsValidDataAndRejectsMissingWrongOrExtraProperties()
    {
        var schemas = Directory.GetFiles(Path.Join(AppContext.BaseDirectory, "schemas"), "*.schema.json");
        Assert.Equal(10, schemas.Length);
        foreach (var file in schemas)
        {
            var schema = JsonNode.Parse(File.ReadAllText(file))!.AsObject();
            var value = Sample(schema).AsObject();
            CodexClient.Validate(value, file);
            if (file.EndsWith("review-classification-v1.schema.json"))
            {
                Assert.Equal(["hasFindings", "schemaVersion"], value.Select(pair => pair.Key).Order());
                Assert.True(value["hasFindings"]!.GetValue<bool>());
            }
            if (file.EndsWith("architecture-assessment-v2.schema.json"))
            {
                var invalid = value.DeepClone().AsObject();
                invalid["workOutcomes"]![0]!["status"] = "implicitly_done";
                Assert.Throws<InvalidDataException>(() => CodexClient.Validate(invalid, file));
            }
            foreach (var property in schema["required"]!.AsArray())
            {
                var invalid = value.DeepClone().AsObject();
                Assert.True(invalid.Remove(property!.ToString()));
                Assert.Throws<InvalidDataException>(() => CodexClient.Validate(invalid, file));
                invalid[property.ToString()] = 42;
                Assert.Throws<InvalidDataException>(() => CodexClient.Validate(invalid, file));
            }
            value["unknown"] = true;
            Assert.Throws<InvalidDataException>(() => CodexClient.Validate(value, file));
        }

        static JsonNode Sample(JsonNode schema)
        {
            if (schema["const"] is { } literal) return literal.DeepClone();
            if (schema["enum"] is JsonArray values) return values[0]!.DeepClone();
            switch (schema["type"]!.ToString())
            {
                case "object":
                    Assert.False(schema["additionalProperties"]!.GetValue<bool>());
                    var obj = new JsonObject();
                    foreach (var pair in schema["properties"]!.AsObject()) obj[pair.Key] = Sample(pair.Value!);
                    return obj;
                case "array": return new JsonArray(Sample(schema["items"]!));
                case "boolean": return true;
                case "string": return "sample";
                default: throw new InvalidDataException("Unhandled schema type");
            }
        }
    }
}
