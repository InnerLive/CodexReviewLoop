using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;

namespace ReviewLoop.Tests;

// Real pipes, a disposable Git worktree and a separate native test executable.
// The fixture always supplies an explicit path, including in error cases.
public sealed class TransportIntegration : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reviewloop-transport-");
    readonly Dictionary<string, string?> original = [];
    readonly List<string> status = [];
    readonly CodexRequest request;
    readonly string log;
    readonly string sequence;
    const string Classification = """{"schemaVersion":"1.0","hasFindings":false}""";
    const string Notice = "This content was flagged for possible cybersecurity risk.";

    public TransportIntegration()
    {
        string repo = Directory.CreateDirectory(Path.Join(root.FullName, "repo ü")).FullName;
        log = Path.Join(root.FullName, "calls.jsonl");
        sequence = Path.Join(root.FullName, "plans.json");
        var fake = Path.Join(AppContext.BaseDirectory, OperatingSystem.IsWindows() ? "FakeCodex.exe" : "FakeCodex");
        request = new CodexRequest("ReviewClassifier", repo, "fake", "low", "Check Ä and 中文.",
            Path.Join(root.FullName, "log folder"), CallId: "call", MaxAttempts: 1, InactivityTimeoutSeconds: 30,
            Status: status.Add, CodexPath: fake, SchemaPath: Path.Join(AppContext.BaseDirectory, "schemas", "review-classification-v1.schema.json"));
        foreach (var name in Environment.GetEnvironmentVariables().Keys.Cast<string>().ToArray())
            if (name.StartsWith("CODEX_REVIEW_LOOP_FAKE_") || name.StartsWith("GIT_")) Set(name, null);
        Set("GIT_CONFIG_GLOBAL", Path.Join(root.FullName, "empty.gitconfig"));
        Set("GIT_CONFIG_NOSYSTEM", "1");
        Set("CODEX_REVIEW_LOOP_FAKE_LOG", log);
        Set("CODEX_REVIEW_LOOP_FAKE_INVOCATION_SEQUENCE", sequence);
        Set("CODEX_REVIEW_LOOP_FAKE_RESULT", Classification);
        var init = new GitClient("git", ProcessRunner.CheckCommandLine).Run(["init", "-q", "-b", "fixture", repo]);
        Assert.Equal(0, init.ExitCode);
    }

    void Set(string key, string? value)
    {
        original.TryAdd(key, Environment.GetEnvironmentVariable(key));
        Environment.SetEnvironmentVariable(key, value);
    }

    void Plan(params object[] entries) => File.WriteAllText(sequence, JsonSerializer.Serialize(entries));
    JsonObject[] Calls => File.ReadLines(log).Select(line => JsonNode.Parse(line)!.AsObject()).ToArray();

    [Fact]
    public void ProbeReturnsOnlyCatalogPlanAndLimitsAndReapsDescendant()
    {
        var path = Path.Join(root.FullName, "child.pid");
        Set("CODEX_REVIEW_LOOP_FAKE_PROBE_CHILD", path);
        Set("CODEX_REVIEW_LOOP_FAKE_PLAN", "pro");
        var probe = CodexClient.Probe(request.CodexPath, true);
        Assert.Contains("high", probe.Catalog["fake"]);
        Assert.Equal("pro", probe.Plan);
        Assert.Empty(probe.Limits);
        Assert.False(File.Exists(log));
        AssertStopped(path);
    }

    [Fact]
    public void CancellingAnUnresponsiveModelProbeStopsItsProcessTree()
    {
        var path = Path.Join(root.FullName, "child.pid");
        Set("CODEX_REVIEW_LOOP_FAKE_PROBE_CHILD", path);
        Set("CODEX_REVIEW_LOOP_FAKE_PROBE_BLOCKED", "true");
        var stopwatch = Stopwatch.StartNew();
        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        Assert.ThrowsAny<OperationCanceledException>(() => CodexClient.Probe(request.CodexPath, token: cancel.Token));
        Assert.True(stopwatch.Elapsed.TotalSeconds < 10);
        AssertStopped(path);
    }

    [Fact]
    public void ProbePagesModelsAndToleratesUnavailableAccountMetadata()
    {
        Set("CODEX_REVIEW_LOOP_FAKE_MODELS", string.Join(',', Enumerable.Range(1, 101).Select(i => "model-" + i)));
        Set("CODEX_REVIEW_LOOP_FAKE_LIMITS", """{"primary":{"usedPercent":35.5,"resetsAt":1700000000},"secondary":{"usedPercent":0}}""");
        var probe = CodexClient.Probe(request.CodexPath);
        Assert.Equal(101, probe.Catalog.Count);
        Assert.Contains("medium", probe.Catalog["model-101"]);
        Assert.Empty(probe.Plan);
        Assert.Equal([new ModelLimit(35.5, 1700000000), new ModelLimit(0, null)], probe.Limits);
        Set("CODEX_REVIEW_LOOP_FAKE_LIMITS", """{"primary":{"usedPercent":"unavailable"}}""");
        var unavailable = CodexClient.Probe(request.CodexPath);
        Assert.Equal(101, unavailable.Catalog.Count);
        Assert.Empty(unavailable.Limits);
    }

    [Fact]
    public void ExecAndResumeUseShortPathsAndDistinctDurableArtifacts()
    {
        Plan(new { threadId = "thread-7" }, new { });
        var result = CodexClient.Invoke(request);
        Assert.True(result.Success, result.FailureReason);
        Assert.False(result.StructuredResult!["hasFindings"]!.GetValue<bool>());
        Assert.Equal("thread-7", result.ThreadId);
        Assert.Equal(new TokenUsage(17, 5, 9), result.Usage);
        Assert.Contains(status, s => s.Contains("12 new input · 5 cached input · 9 output tokens"));
        var first = File.ReadAllText(result.ResultPath);
        File.Delete(Path.ChangeExtension(result.JsonlPath, ".stderr.txt"));
        var second = CodexClient.Invoke(request with { Mode = "Resume", ThreadId = result.ThreadId, Speed = "fast" });
        Assert.True(second.Success, second.FailureReason);
        Assert.EndsWith("-run2.result.json", second.ResultPath);
        Assert.Equal(first, File.ReadAllText(result.ResultPath));
        Assert.Equal(["exec", "resume"], Calls.Select(c => c["callKind"]!.ToString()));
        Assert.Contains(Calls[0]["arguments"]!.AsArray(), a => a!.ToString() == "service_tier='default'");
        Assert.Contains(Calls[1]["arguments"]!.AsArray(), a => a!.ToString() == "service_tier='fast'");
        Assert.All(Calls, c =>
        {
            Assert.Equal(request.Prompt, c["prompt"]!.ToString());
            Assert.False(Path.IsPathRooted(c["resultPath"]!.ToString()));
            Assert.Equal(request.SchemaPath, Path.GetFullPath(c["schemaPath"]!.ToString(), request.LogRoot));
            var args = c["arguments"]!.AsArray().Select(arg => arg!.ToString()).ToArray();
            Assert.Equal(request.RepoPath, Path.GetFullPath(args[Array.IndexOf(args, "-C") + 1], request.LogRoot));
        });
    }

    [Theory]
    [InlineData("service tier unavailable", "fast_unavailable")]
    [InlineData("unauthorized", "authentication")]
    public void FastRequestKeepsItsTierAndDoesNotFallback(string stderr, string kind)
    {
        Plan(new { stderr, exitCode = 1 });
        var result = CodexClient.Invoke(request with { Speed = "fast", MaxAttempts = 3 });
        Assert.Equal(kind, result.FailureKind);
        Assert.Contains(Assert.Single(Calls)["arguments"]!.AsArray(), a => a!.ToString() == "service_tier='fast'");
    }

    [Fact]
    public void LongReviewerGuidanceRoundTripsAndWindowsOverflowsFailBeforeLaunch()
    {
        var guidance = new string('a', 1200) + " 你好 😀 \"example\"";
        Plan(new { result = "No findings." });
        var review = request with { Role = "Reviewer", Mode = "Review", Prompt = "", SchemaPath = "", ReviewBase = "HEAD", DeveloperInstructions = guidance };
        Assert.True(CodexClient.Invoke(review).Success);
        var args = Calls[0]["arguments"]!.AsArray().Select(arg => arg!.ToString());
        var setting = Assert.Single(args, x => x.StartsWith("developer_instructions="));
        Assert.Equal(guidance, JsonSerializer.Deserialize<string>(setting.Split('=', 2)[1]));
        if (!OperatingSystem.IsWindows()) return;
        var error = Assert.Throws<InvalidOperationException>(() => CodexClient.Invoke(review with { DeveloperInstructions = new string('a', 40000) }));
        Assert.Contains("maximum is 32767", error.Message);
        Assert.Single(Calls);
    }

    [Fact]
    public void NativeReviewHasNoPromptAndPreservesLongTextOutsideDiagnosticTail()
    {
        var text = new string('x', 71000) + "\nNo findings.";
        Plan(new { result = text });
        var result = CodexClient.Invoke(request with { Role = "Reviewer", Mode = "Review", Prompt = "", SchemaPath = "", ReviewBase = "HEAD" });
        Assert.True(result.Success, result.FailureReason);
        Assert.Equal(text.ReplaceLineEndings(), result.FinalMessage);
        Assert.Equal("", Assert.Single(Calls)["prompt"]!.ToString());
        Assert.Contains(status, s => s.Contains("usage not reported by CLI"));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("""{"schemaVersion":"1.0","hasFindings":true,"extra":false}""")]
    [InlineData("""{"schemaVersion":"1.0","hasFindings":true,"hasFindings":false}""")]
    [InlineData("""{"schemaVersion":"1.0","hasFindings":"false"}""")]
    [InlineData("null")]
    public void InvalidStructuredOutputCannotSucceed(string result)
    {
        Plan(new { result });
        var call = CodexClient.Invoke(request);
        Assert.False(call.Success);
        Assert.Equal("invalid_structured_output", call.FailureKind);
        Assert.Empty(call.FinalMessage);
    }

    [Fact]
    public void RejectsUnsupportedSchemaBeforeLaunching()
    {
        var path = Path.Join(root.FullName, "schema.json");
        File.WriteAllText(path, """{"type":"array","uniqueItems":true}""");
        Assert.Throws<InvalidDataException>(() => CodexClient.Invoke(request with { SchemaPath = path }));
        Assert.False(File.Exists(log));
    }

    [Fact]
    public void InvalidJsonRetriesOnOriginalThread()
    {
        Plan(new { threadId = "original", result = "bad" }, new { });
        var result = CodexClient.Invoke(request with { MaxAttempts = 2 });
        Assert.True(result.Success, result.FailureReason);
        Assert.Equal("invalid_structured_output", result.Attempts[0].FailureKind);
        Assert.Equal("original", Calls[1]["resumeThreadId"]!.ToString());
        Assert.DoesNotContain("bad", File.ReadAllText(result.ResultPath));
    }

    [Fact]
    public void SemanticRejectionResumesSameThreadAndDeletesStaleOutput()
    {
        Plan(new { threadId = "original" }, new { skipResult = true });
        var result = CodexClient.Invoke(request with
        {
            MaxAttempts = 2,
            ValidateStructuredResult = _ => throw new InvalidDataException("missing evidence")
        });
        Assert.False(result.Success);
        Assert.Equal("invalid_structured_output", result.Attempts[0].FailureKind);
        Assert.Equal("invalid_output", result.Attempts[1].FailureKind);
        Assert.Equal("original", Calls[1]["resumeThreadId"]!.ToString());
        Assert.Contains("missing evidence", Calls[1]["prompt"]!.ToString());
        Assert.False(File.Exists(result.ResultPath));
    }

    [Theory]
    [InlineData(true, "resume")]
    [InlineData(false, "exec")]
    public void RetriesGenuineTransientErrorsKeepingUsageAndPriorLogs(bool emitThread, string retry)
    {
        Plan(new { emitThread, exitCode = 1, stderr = "connection reset 500" }, new { });
        var result = CodexClient.Invoke(request with { MaxAttempts = 2 });
        Assert.True(result.Success, result.FailureReason);
        Assert.Equal(retry, Calls[1]["callKind"]!.ToString());
        Assert.Equal("transient", result.Attempts[0].FailureKind);
        Assert.Equal(new TokenUsage(34, 10, 18), result.Usage);
        Assert.Contains("connection reset", File.ReadAllText(Path.ChangeExtension(result.JsonlPath, ".stderr.txt")));
        if (!emitThread) Assert.Contains(request.Prompt, Calls[1]["prompt"]!.ToString());
    }

    [Fact]
    public void RetryChecksRepositoryBeforeStartingAnotherProcess()
    {
        Plan(new { stderr = "connection reset", exitCode = 1 });
        var call = request with { MaxAttempts = 2, BeforeRetry = () => throw new InvalidDataException("identity mismatch") };
        Assert.Throws<InvalidDataException>(() => CodexClient.Invoke(call));
        Assert.Single(Calls);
    }

    [Fact]
    public void FailureDoesNotExposeCommandTranscriptOrLeakSecretsIntoRetryDecisions()
    {
        Plan(new
        {
            stderr = "Broken. Authorization: Bearer must-be-secret",
            exitCode = 1,
            commands = new[] { new { command = "private-command", exitCode = 1, output = "timeout 500 password=must-be-secret" } }
        });
        var result = CodexClient.Invoke(request with { MaxAttempts = 2 });
        Assert.Equal("cli_error", result.FailureKind);
        Assert.Single(Calls);
        Assert.DoesNotContain("private-command", result.FailureReason);
        Assert.DoesNotContain("must-be-secret", result.FailureReason);
        Assert.DoesNotContain("private-command", string.Join('\n', status));
        Assert.All(Directory.EnumerateFiles(request.LogRoot), file => Assert.DoesNotContain("must-be-secret", File.ReadAllText(file)));
    }

    [Fact]
    public void DirtyThreadlessFixerCannotRunAgain()
    {
        Plan(new { emitThread = false, result = "invalid", mutations = new[] { new { path = "partial.txt", content = "owned" } } });
        var result = CodexClient.Invoke(request with { Role = "Fixer", MaxAttempts = 3 });
        Assert.Equal("unsafe_partial_mutation", result.FailureKind);
        Assert.Single(result.Attempts);
        Assert.Equal("owned", File.ReadAllText(Path.Join(request.RepoPath, "partial.txt")));
    }

    [Fact]
    public void FailedCommandsMalformedEventsAndQuotedSafeguardsDoNotRestartTheTurn()
    {
        Plan(new
        {
            rawEvents = new[] { "broken-event",
            """{"type":"item.completed","item":{"type":"command_execution","command":"policy","status":"declined","exit_code":1}}""",
            """{"type":"error","message":"authorization:secret-text","authorization":"secret-text","nested":{"access_token":"secret-text"}}"""
        },
            commands = new[] {
            new {command = "rg needle", exitCode = 1, output = ""},
            new {command = "custom_test", exitCode = 2, output = Notice},
            new {command = "custom_test", exitCode = 0, output = "now passing"}
        }
        });
        var result = CodexClient.Invoke(request with { MaxAttempts = 3 });
        Assert.True(result.Success, result.FailureReason);
        Assert.Single(Calls);
        var transcript = File.ReadAllText(result.JsonlPath);
        Assert.Contains("now passing", transcript);
        Assert.Contains("declined", transcript);
        Assert.DoesNotContain("secret-text", transcript);
        Assert.Contains("malformed", string.Join('\n', status));
        Assert.DoesNotContain(status, line => line.Contains("custom_test") || line.Contains("declined") || line.Contains("secret-text"));
    }

    [Fact]
    public void ExplicitTurnFailureOutranksValidOutput()
    {
        Plan(new { rawEvents = new[] { """{"type":"turn.failed","error":{"message":"failed"}}""" } });
        var result = CodexClient.Invoke(request);
        Assert.Equal("turn_failed", result.FailureKind);
        Assert.Null(result.StructuredResult);
        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public void ModelSafeguardsAreTerminalEvenWithZeroExitAndTransientLookingCommandText()
    {
        Plan(new
        {
            rawEvents = new[] {
            """{"type":"item.completed","item":{"type":"command_execution","aggregated_output":"timeout 500"}}""",
            """{"type":"turn.failed","error":{"code":"cyber_policy","message":"Policy check blocked."}}"""
        }
        });
        var result = CodexClient.Invoke(request with { MaxAttempts = 3 });
        Assert.Equal("cyber_safeguard", result.FailureKind);
        Assert.Single(Calls);
        Assert.Empty(result.FinalMessage);
        Assert.Null(result.StructuredResult);
    }

    [Fact]
    public void NativeStderrSafeguardSurvivesLargeOutput()
    {
        Plan(new { exitCode = 1, stderr = "Error: " + Notice + "\n" + new string('x', 70000) + " timeout 500" });
        var result = CodexClient.Invoke(request with { Role = "Reviewer", Mode = "Review", SchemaPath = "", Prompt = "", ReviewBase = "HEAD", MaxAttempts = 3 });
        Assert.Single(Calls);
        Assert.Equal("cyber_safeguard", result.FailureKind);
        Assert.Contains(Notice, result.FailureReason);
    }

    [Fact]
    public void BrokenInputCannotReturnSuccessfulResult()
    {
        Set("CODEX_REVIEW_LOOP_FAKE_CLOSE_INPUT", "true");
        Plan(new { });
        var result = CodexClient.Invoke(request with { Prompt = new string('x', 8000000) });
        Assert.False(result.Success);
        Assert.Equal("input_write_error", result.FailureKind);
    }

    [Fact]
    public void LogsAndReturnedStructuredResultAreRedactedBeforeUse()
    {
        const string secret = "must-never-be-stored";
        Plan(new { stderr = "password=" + secret, result = new { schemaVersion = "2.0", reviewerFeedback = "authorization=" + secret, architectFeedback = "check", fixerFeedback = "correct" } });
        var result = CodexClient.Invoke(request with
        {
            Role = "Critic",
            OutputMode = "detailed",
            SchemaPath = Path.Join(AppContext.BaseDirectory, "schemas", "critic-v2.schema.json")
        });
        Assert.True(result.Success, result.FailureReason);
        Assert.DoesNotContain(secret, result.StructuredResult!.ToJsonString());
        Assert.DoesNotContain(secret, string.Join('\n', status));
        Assert.All(Directory.EnumerateFiles(request.LogRoot), file => Assert.DoesNotContain(secret, File.ReadAllText(file)));
    }

    [Fact]
    public void TimeoutReapsDescendantAndReportsInactivity()
    {
        var path = Path.Join(root.FullName, "child.pid");
        Plan(new { childPidPath = path, hangMs = 30000 });
        var result = CodexClient.Invoke(request with { InactivityTimeoutSeconds = 3, HeartbeatSeconds = 1 });
        Assert.Equal(124, result.ExitCode);
        Assert.Equal("timeout", result.FailureKind);
        Assert.Contains("inactive for", result.FailureReason);
        Assert.Contains("Logs:", result.FailureReason);
        Assert.Contains(status, line => line.Contains("last activity"));
        AssertStopped(path);
    }

    [Fact]
    public void ProductiveRoleCanOutliveInactivityWindowAndCheckpointThreadWhileStreaming()
    {
        Plan(new { commands = new[] { new { command = "one", delayMs = 1200 }, new { command = "two", delayMs = 1200 } } });
        string? saved = null;
        bool sawLiveLog = false;
        var result = CodexClient.Invoke(request with
        {
            InactivityTimeoutSeconds = 2,
            OutputMode = "balanced",
            OnThreadStarted = id => saved = id,
            Status = text =>
            {
                if (!text.Contains("Agent command: one")) return;
                var file = Directory.GetFiles(request.LogRoot, "*.jsonl").Single();
                using var reader = new StreamReader(new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite));
                sawLiveLog = reader.ReadToEnd().Contains(saved!) && Directory.GetFiles(request.LogRoot, "*.result.json").Length == 0;
            }
        });
        Assert.True(result.Success, result.FailureReason);
        Assert.True(sawLiveLog);
        Assert.Equal(result.ThreadId, saved);
        Assert.True(result.FinishedAt - result.StartedAt > TimeSpan.FromSeconds(2));
    }

    [Fact]
    public void DisabledInactivityStillHonorsCancellationAfterCheckpoint()
    {
        Plan(new { hangMs = 30000 });
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        string? saved = null;
        var call = request with { InactivityTimeoutSeconds = 0, OnThreadStarted = id => { saved = id; stop.Cancel(); } };
        Assert.Throws<OperationCanceledException>(() => CodexClient.Invoke(call, stop.Token));
        Assert.NotNull(saved);
        Assert.Single(Calls);
    }

    [Fact]
    public void ProcessRunnerLogsFullOutputButRetainsOnlyBoundedTails()
    {
        var output = Path.Join(root.FullName, "stdout");
        var info = CodexClient.Launcher(request.CodexPath, ["exec", "-C", request.RepoPath, "-"]);
        Plan(new { rawEvents = Enumerable.Repeat(new string('x', 200), 5000) });
        var result = ProcessRunner.Run(info, output, Path.Join(root.FullName, "stderr"), 30);
        Assert.Equal(0, result.ExitCode);
        Assert.True(result.Stdout.Length <= 65536);
        Assert.True(new FileInfo(output).Length > 500000);
    }

    static void AssertStopped(string path)
    {
        int id = int.Parse(File.ReadAllText(path));
        try
        {
            using var child = Process.GetProcessById(id);
            if (child.WaitForExit(3000)) return;
            if (OperatingSystem.IsLinux() && File.ReadAllText($"/proc/{id}/stat").Contains(") Z ")) return;
            Assert.Fail("Owned child still running.");
        }
        catch (ArgumentException) { } // PID no longer present.
    }

    public void Dispose()
    {
        foreach (var (key, value) in original) Environment.SetEnvironmentVariable(key, value);
        Fixture.DeleteTemporaryRoot(root);
    }
}
