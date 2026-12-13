using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ReviewLoop;

internal sealed record TokenUsage(long InputTokens = 0, long CachedInputTokens = 0,
    long OutputTokens = 0, long ReasoningOutputTokens = 0)
{
    public static TokenUsage operator +(TokenUsage a, TokenUsage b) => new(
        a.InputTokens + b.InputTokens, a.CachedInputTokens + b.CachedInputTokens,
        a.OutputTokens + b.OutputTokens, a.ReasoningOutputTokens + b.ReasoningOutputTokens);
}

// Only service events may determine a role's outcome. An exploratory command's
// text (even when it quotes a service error) never constitutes a service decision.
internal sealed class ProcessEvents(CodexRequest request)
{
    internal static readonly JsonSerializerOptions Json = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    internal static readonly JsonDocumentOptions Strict = new() { AllowDuplicateProperties = false };
    static readonly Regex PrivateKey = new(@"^(?:access[_-]?token|refresh[_-]?token|id[_-]?token|authorization|api[_-]?key|client[_-]?secret|secret|password|reasoning|chain.of.thought)$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex SafetyNotice = new(@"^(?:error:\s*)?This content was flagged for possible cybersecurity risk(?:\.|\s|$)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    static readonly Regex EmptySearch = new("""(?i)^\s*(?:(?:"[^"]*(?:pwsh|powershell|cmd)(?:\.exe)?"|\S*(?:pwsh|powershell|cmd)(?:\.exe)?)\s+.*?(?:-Command|-c|/c)\s+)?['"]?\s*(?:&\s*)?(?:"[^"]*[\\/])?rg(?:\.exe)?"?\s""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    readonly bool native = request.Mode == "Review";
    readonly bool detailed = request.OutputMode == "detailed";
    int actions;
    internal string Activity => native ? "review active" : $"{actions} CLI actions";
    internal string ThreadId { get; private set; } = "";
    internal string SafetyError { get; private set; } = "";
    internal string Diagnostic { get; private set; } = "";
    internal int TurnFailedCount { get; private set; }
    internal int MalformedEventCount { get; private set; }
    internal int EventStreamLossCount { get; private set; }
    internal int AdvisoryErrorCount { get; private set; }
    internal int DeclinedCommandCount { get; private set; }
    internal int FailedCommandCount { get; private set; }
    internal TokenUsage Usage { get; private set; } = new();

    // Preserve valid JSONL and retain every property so validation can still
    // reject unknown keys, even when their values have to be redacted.
    internal static void Sanitize(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject obj:
                bool reasoning = Text(obj["type"]) is "reasoning" or "reasoning_summary" or "reasoning_text";
                foreach (var (key, value) in obj.ToArray())
                {
                    if (PrivateKey.IsMatch(key) || (reasoning && key != "type" && key != "id"))
                        obj[key] = "[redacted]";
                    else Sanitize(value);
                }
                break;
            case JsonArray array:
                foreach (var value in array.ToArray()) Sanitize(value);
                break;
            case JsonValue v when v.TryGetValue<string>(out var text):
                var safe = Safe.Text(text);
                if (safe != text) node.ReplaceWith(safe);
                break;
        }
    }

    static JsonObject? Parse(string line)
    {
        if (!line.AsSpan().TrimStart().StartsWith("{")) return null;
        try { return JsonNode.Parse(line, documentOptions: Strict) as JsonObject; }
        catch (JsonException) { return null; }
    }

    static string Text(JsonNode? node) => node is JsonValue v && v.TryGetValue<string>(out var s) ? s : "";
    static long Number(JsonNode? node) => long.TryParse(node?.ToString(), out var number) ? number : 0;

    internal static string Redact(string line)
    {
        if (Parse(line) is not { } parsed) return Safe.Text(line);
        Sanitize(parsed);
        return parsed.ToJsonString(Json);
    }

    internal static IEnumerable<string> Excerpt(string text, int limit = 8)
    {
        var lines = text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        int start = (limit + 1) / 2;
        if (lines.Length > limit)
            lines = [.. lines[..start], $"... {lines.Length - limit} line(s) omitted ...", .. lines[(lines.Length - limit + start)..]];
        return lines.Select(line => line.Length > 220 ? line[..220] + "…" : line);
    }

    internal void Error(string line)
    {
        if (Parse(line) is { } parsed) ObserveError(parsed, false);
        else if (SafetyNotice.IsMatch(line.Trim())) SafetyError = line.Trim();
    }

    internal string Output(string line)
    {
        if (native) return Redact(line);
        if (Parse(line) is not { } e)
        {
            MalformedEventCount++;
            request.Status?.Invoke("Codex emitted malformed JSONL; observability for this role is incomplete.");
            var safe = Safe.Text(line);
            if (detailed) request.Status?.Invoke(safe);
            return Diagnostic = safe;
        }
        Sanitize(e);
        string type = Text(e["type"]);
        var item = e["item"] as JsonObject;
        switch (type)
        {
            case "thread.started":
                var id = Text(e["thread_id"]);
                if (string.IsNullOrWhiteSpace(id)) id = Text(e["threadId"]);
                if (!string.IsNullOrWhiteSpace(id) && ThreadId != id)
                {
                    ThreadId = id;
                    request.OnThreadStarted?.Invoke(id);
                }
                break;
            case "turn.completed" when e["usage"] is JsonObject u:
                Usage += new TokenUsage(Number(u["input_tokens"]), Number(u["cached_input_tokens"]),
                    Number(u["output_tokens"]), Number(u["reasoning_output_tokens"]));
                break;
            case "item.started":
                actions++;
                if (Text(item?["type"]) == "command_execution" && request.OutputMode != "compact")
                    request.Status?.Invoke("Agent command: " + Text(item?["command"]));
                break;
            case "item.completed" when item != null && Text(item["type"]) == "command_execution":
                ObserveCommand(item);
                break;
        }
        ObserveError(e, true);
        return e.ToJsonString(Json);
    }

    void ObserveError(JsonObject e, bool report)
    {
        var type = Text(e["type"]);
        var item = e["item"] as JsonObject;
        var error = type switch
        {
            "error" or "turn.failed" => e["error"] as JsonObject ?? e,
            "item.started" or "item.completed" when Text(item?["type"]) == "error" => item,
            _ => null
        };
        if (error == null) return;
        var message = Text(error["message"] ?? e["message"]).Trim();
        if (Text(error["code"] ?? e["code"]) == "cyber_policy" || SafetyNotice.IsMatch(message))
            SafetyError = message.Length > 0 ? message : "Codex cybersecurity safeguard blocked the request (cyber_policy).";
        if (!report) return;
        if (message.Length > 0) Diagnostic = message;
        if (type == "turn.failed") TurnFailedCount++;
        else if (Regex.IsMatch(message, @"(?i)^in-process app-server event stream lagged; dropped \d+ events\b"))
            EventStreamLossCount++;
        else if (message.StartsWith("Skill descriptions were shortened to fit", StringComparison.OrdinalIgnoreCase))
        {
            if (!detailed) return;
        }
        else AdvisoryErrorCount++;
        request.Status?.Invoke(message.Length > 0 ? message : "Codex reported an error.");
    }

    void ObserveCommand(JsonObject item)
    {
        long code = Number(item["exit_code"]);
        var command = Text(item["command"]);
        var output = Text(item["aggregated_output"]);
        if (code == 0)
        {
            if (detailed) request.Status?.Invoke($"Agent command completed: {command}");
            return;
        }
        if (code == 1 && string.IsNullOrWhiteSpace(output) && EmptySearch.IsMatch(command))
        {
            if (detailed) request.Status?.Invoke($"Agent search returned no results: {command}");
            return;
        }
        bool declined = Text(item["status"]) == "declined" || Regex.IsMatch(output, @"(?i)rejected:\s+blocked by policy");
        if (declined) DeclinedCommandCount++; else FailedCommandCount++;
        if (request.OutputMode == "compact" || request.Status == null) return;
        request.Status(declined ? $"Agent command was declined by Codex policy; role continues: {command}"
            : $"Agent command failed; role continues (exit code {code}): {command}");
        foreach (var excerpt in Excerpt(output, 4)) request.Status(excerpt);
    }
}
