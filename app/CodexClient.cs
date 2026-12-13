using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Json.Schema;

namespace ReviewLoop;

internal sealed record CodexRequest(string Role, string RepoPath, string Model, string Thinking, string Prompt,
    string LogRoot, string Speed = "standard", string Mode = "Exec", string ThreadId = "", string ReviewBase = "",
    string SchemaPath = "", string CodexPath = "", int MaxAttempts = 3, string CallId = "",
    string DeveloperInstructions = "", long InactivityTimeoutSeconds = 1800, Action<string>? OnThreadStarted = null,
    Action<JsonObject>? ValidateStructuredResult = null, Action<string>? Status = null,
    string OutputMode = "compact", int HeartbeatSeconds = 30, Action? BeforeRetry = null);

internal sealed record CodexAttempt(int Attempt, int ExitCode, string FailureKind, string ThreadId,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt);
internal sealed record CodexResult(bool Success, string CallId, string Role, string Model, string Thinking, string Speed,
    int ExitCode, string FailureKind, string FailureReason, string ThreadId, TokenUsage Usage, string FinalMessage,
    JsonObject? StructuredResult, string[] Arguments, string JsonlPath, string ResultPath, CodexAttempt[] Attempts,
    DateTimeOffset StartedAt, DateTimeOffset FinishedAt);

internal static partial class CodexClient
{
    const int MaxResultBytes = 10 * 1024 * 1024;

    internal static string ArtifactStem(string callId, string role) =>
        Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(callId)))[..12] + "-" +
        Regex.Replace(role.ToLowerInvariant(), "[^a-z0-9-]+", "-").Trim('-');

    static string UniqueStem(CodexRequest request)
    {
        var path = Path.Join(request.LogRoot, ArtifactStem(request.CallId, request.Role));
        string stem = path;
        string[] logs = [".jsonl", ".stdout.txt", ".stderr.txt", ".result.json", ".result.txt"];
        for (int i = 2; logs.Any(suffix => File.Exists(stem + suffix)); i++)
            stem = $"{path}-run{i}";
        return stem;
    }

    static JsonSchema Schema(string path)
    {
        var text = File.ReadAllText(path);
        if (Regex.IsMatch(text, @"""uniqueItems""\s*:"))
            throw new InvalidDataException($"Codex Structured Output schema '{path}' uses unsupported JSON Schema keyword uniqueItems.");
        return JsonSchema.FromText(text);
    }

    internal static void Validate(JsonObject value, string schemaPath)
    {
        if (!Schema(schemaPath).Evaluate(value).IsValid)
            throw new InvalidDataException("Final response violates the JSON schema.");
    }

    internal static string[] Arguments(CodexRequest request, string resultPath = "")
    {
        if (request.Mode is not ("Exec" or "Resume" or "Review")) throw new ArgumentException("Unknown Codex mode.");
        if (request.Speed is not ("standard" or "fast")) throw new ArgumentException("Unknown Codex speed.");
        bool review = request.Mode == "Review";
        if (review && (string.IsNullOrWhiteSpace(request.ReviewBase) || request.Prompt.Length > 0 ||
            request.SchemaPath.Length > 0 || request.ThreadId.Length > 0))
            throw new ArgumentException("Native Codex review requires a base and accepts no prompt, schema or thread.");
        if (request.Mode == "Resume" && string.IsNullOrWhiteSpace(request.ThreadId))
            throw new ArgumentException("ThreadId is required for a resume call.");
        if (!Directory.Exists(request.RepoPath)) throw new DirectoryNotFoundException(request.RepoPath);
        var args = new List<string>();
        if (!review) args.AddRange(["exec", "--json", "--ignore-user-config", "--ignore-rules"]);
        var tier = request.Speed == "fast" ? "fast" : "default";
        args.AddRange(["--yolo", "-C", Compact(request.RepoPath, request.LogRoot), "-m", request.Model,
            "-c", $"model_reasoning_effort='{request.Thinking.ToLowerInvariant()}'", "-c", $"service_tier='{tier}'"]);
        if (tier == "fast") args.AddRange(["--enable", "fast_mode"]);
        if (request.SchemaPath.Length > 0)
        {
            _ = Schema(request.SchemaPath);
            args.AddRange(["--output-schema", Compact(request.SchemaPath, request.LogRoot)]);
        }
        if (!review && resultPath.Length > 0) args.AddRange(["-o", Compact(resultPath, request.LogRoot)]);
        static string Quote(string value) => JsonSerializer.Serialize(value, ProcessEvents.Json);
        if (request.DeveloperInstructions.Length > 0)
            args.AddRange(["-c", "developer_instructions=" + Quote(request.DeveloperInstructions)]);
        if (review) args.AddRange(["-c", "review_model=" + Quote(request.Model), "review", "--base", request.ReviewBase]);
        else if (request.Mode == "Resume") args.AddRange(["resume", request.ThreadId, "-"]);
        else args.Add("-");
        return args.ToArray();
    }

    internal static string FailureKind(int code, string diagnostic)
    {
        if (code == 0) return "none";
        if (code == 124) return "timeout";
        if (Regex.IsMatch(diagnostic, @"(?i)(fast mode|service tier).*(not available|unsupported|not supported|unavailable)"))
            return "fast_unavailable";
        if (Regex.IsMatch(diagnostic, @"(?i)authentication|unauthorized|not logged in|login required|credential"))
            return "authentication";
        return Regex.IsMatch(diagnostic, @"(?i)rate.?limit|temporar|timed? out|timeout|connection reset|connection refused|\b50[0234]\b")
            ? "transient" : "cli_error";
    }

    internal static bool Retryable(string kind) => kind is "transient" or "timeout" or "invalid_output"
        or "invalid_structured_output" or "input_write_error" or "turn_failed";

    internal static int RetryDelay(int attempt) => Math.Min(8, 1 << attempt);

    static CodexRequest Retry(CodexRequest original, string thread, string reason)
    {
        if (original.Mode == "Review") return original;
        var name = thread.Length > 0 ? "technical-retry-resume.md" : "technical-retry-fresh.md";
        var template = File.ReadAllText(Path.Join(AppContext.BaseDirectory, "prompts", name));
        string prompt = Regex.Replace(template, @"\{\{(ROLE|FAILURE_REASON|ORIGINAL_TASK)\}\}", m => m.Groups[1].Value switch
        {
            "ROLE" => original.Role,
            "FAILURE_REASON" => reason,
            _ => original.Prompt
        });
        return original with { Mode = thread.Length > 0 ? "Resume" : "Exec", ThreadId = thread, Prompt = prompt };
    }

    static bool Clean(string repo)
    {
        var status = new GitClient("git", ProcessRunner.CheckCommandLine).Run(["-C", repo, "status", "--porcelain",
            "--untracked-files=all", "--ignore-submodules=none"]);
        return status.ExitCode == 0 && string.IsNullOrWhiteSpace(status.Stdout);
    }

    static string ReadResult(string path, bool native, out bool oversized)
    {
        oversized = false;
        if (!File.Exists(path)) return "";
        long length = new FileInfo(path).Length;
        oversized = length > MaxResultBytes;
        var data = oversized ? $"[redacted oversized result: {length} bytes exceeds the {MaxResultBytes}-byte limit]"
            : File.ReadAllText(path);
        var safe = native ? Safe.Text(data).TrimEnd('\r', '\n') : ProcessEvents.Redact(data);
        File.WriteAllText(path, safe);
        return safe;
    }

    internal static CodexResult Invoke(CodexRequest request, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        if (request.MaxAttempts is < 1 or > 5) throw new ArgumentOutOfRangeException(nameof(request.MaxAttempts));
        // A Fixer retry needs the driver's durable mutation checkpoint and exact candidate identity.
        var max = request.Role == "Fixer" ? 1 : request.MaxAttempts;
        var executable = Resolve(request.CodexPath);
        request = request with
        {
            RepoPath = Path.GetFullPath(request.RepoPath),
            LogRoot = Path.GetFullPath(request.LogRoot),
            CallId = request.CallId.Length > 0 ? request.CallId : Guid.NewGuid().ToString("N")
        };
        Directory.CreateDirectory(request.LogRoot);
        bool clean = Clean(request.RepoPath);
        bool native = request.Mode == "Review";
        var stem = UniqueStem(request);
        var stdout = stem + (native ? ".stdout.txt" : ".jsonl");
        var stderr = stem + ".stderr.txt";
        var result = stem + (native ? ".result.txt" : ".result.json");
        var records = new List<CodexAttempt>();
        var started = DateTimeOffset.UtcNow;
        var thread = request.ThreadId;
        var usage = new TokenUsage();
        var current = request;
        var status = request.Status;
        for (int attempt = 1; ; attempt++)
        {
            token.ThrowIfCancellationRequested();
            File.Delete(result);
            var arguments = Arguments(current, result);
            var info = Launcher(executable, arguments, request.LogRoot);
            status?.Invoke($"{request.Role} · {request.Model}/{request.Thinking} · {request.Speed} · attempt {attempt}/{max}");
            var events = new ProcessEvents(current);
            ProcessResult process;
            try
            {
                process = ProcessRunner.Run(info, stdout, stderr, request.InactivityTimeoutSeconds, token, status,
                    displayName: request.Role, heartbeatSeconds: request.HeartbeatSeconds, outputMode: request.OutputMode,
                    input: native ? null : current.Prompt, events: events, append: !native && attempt > 1);
            }
            catch
            {
                // Codex can leave the result on disk before a cancellation or a
                // failing checkpoint callback interrupts the process.
                if (!native) ReadResult(result, false, out _);
                throw;
            }
            usage += events.Usage;
            if (events.ThreadId.Length > 0) thread = events.ThreadId;
            var text = ReadResult(native ? stdout : result, native, out var oversized);
            token.ThrowIfCancellationRequested();
            int exit = process.ExitCode;
            // The raw JSONL tail includes commands and untrusted command output.
            // Keep it in the diagnostic file, out of retry prompts and checkpoints.
            var reason = exit == 0 ? "" : string.Join(Environment.NewLine, process.Stderr, events.Diagnostic).Trim();
            if (exit != 0 && reason.Length == 0)
                reason = $"Codex exited with code {exit}. See the role logs for details.";
            var kind = FailureKind(exit, reason);
            JsonObject? structured = null;
            if (events.SafetyError.Length > 0)
                (exit, kind, reason) = (exit == 0 ? 5 : exit, "cyber_safeguard", events.SafetyError);
            else if (process.InputWriteFailed)
                (exit, kind, reason) = (5, "input_write_error", "Codex closed its input pipe before the role prompt was fully delivered: " + process.InputWriteFailureReason);
            else if (exit == 0 && events.TurnFailedCount > 0)
                (exit, kind, reason) = (5, "turn_failed", "Codex reported turn.failed even though the process exited successfully.");
            else if (exit == 0 && (oversized || string.IsNullOrWhiteSpace(text)))
                (exit, kind, reason) = (4, "invalid_output", oversized ? $"Final result exceeded the {MaxResultBytes}-byte safety limit." : "Final result is missing or empty.");
            else if (exit == 0 && current.SchemaPath.Length > 0)
            {
                try
                {
                    structured = JsonNode.Parse(text, documentOptions: ProcessEvents.Strict) as JsonObject
                        ?? throw new InvalidDataException("Expected a JSON object.");
                    Validate(structured, current.SchemaPath);
                    current.ValidateStructuredResult?.Invoke(structured);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    (exit, kind, reason) = (4, "invalid_structured_output", Safe.Text(ex.Message));
                }
            }

            if (Retryable(kind) && clean && thread.Length == 0 && !Clean(request.RepoPath))
            {
                kind = "unsafe_partial_mutation";
                reason = "The mutating role changed the worktree but returned no thread ID; a fresh automatic retry would be unsafe.";
            }
            records.Add(new(attempt, exit, kind, thread, process.StartedAt, process.FinishedAt));
            if (exit == 0)
            {
                File.WriteAllText(result, text);
                var count = usage is { InputTokens: 0, CachedInputTokens: 0, OutputTokens: 0 } ? "usage not reported by CLI" :
                    $"{Math.Max(0, usage.InputTokens - usage.CachedInputTokens)} new input · {usage.CachedInputTokens} cached input · {usage.OutputTokens} output tokens";
                status?.Invoke($"{request.Role} completed · {ConsoleRenderer.Duration(process.Duration)} · {count}");
            }
            else if (attempt < max && Retryable(kind))
            {
                current = Retry(request, thread, reason);
                var delay = RetryDelay(attempt);
                status?.Invoke($"{request.Role}: {kind}; retrying in {delay}s{(thread.Length > 0 ? " on the same thread" : "")}.");
                if (token.WaitHandle.WaitOne(TimeSpan.FromSeconds(delay))) token.ThrowIfCancellationRequested();
                request.BeforeRetry?.Invoke();
                continue;
            }
            else
            {
                status?.Invoke($"{request.Role} failed ({kind}, exit code {exit})");
                foreach (var line in ProcessEvents.Excerpt(reason)) status?.Invoke(line);
            }
            return new(exit == 0, request.CallId, request.Role, request.Model, request.Thinking, request.Speed,
                exit, kind, reason, thread, usage, exit == 0 ? text : "", structured, arguments, stdout, result,
                records.ToArray(), started, DateTimeOffset.UtcNow);
        }
    }
}
