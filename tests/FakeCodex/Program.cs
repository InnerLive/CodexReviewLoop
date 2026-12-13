using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

// Standalone deterministic peer. Never invoke a real model or interpret shell text.
Console.OutputEncoding = new UTF8Encoding(false);
Console.InputEncoding = new UTF8Encoding(false);
string? Env(string name) => Environment.GetEnvironmentVariable("CODEX_REVIEW_LOOP_FAKE_" + name);
string Option(string flag) => Array.IndexOf(args, flag) is int i && i >= 0 ? args[i + 1] : "";
void Emit(object data) { Console.WriteLine(JsonSerializer.Serialize(data)); Console.Out.Flush(); }
static bool WaitForMarker(string path)
{
    var clock = Stopwatch.StartNew();
    while (!File.Exists(path) && clock.Elapsed.TotalSeconds < 90) Thread.Sleep(50);
    return File.Exists(path);
}
if (args is ["sleep"]) { Thread.Sleep(120000); return 0; }
if (args is ["fail", ..]) return 7;
if (args is ["gate", var marker, ..])
{
    File.AppendAllText(marker, "checked\n");
    if (args is [_, _, "--fail"]) return 7;
    if (args.Length > 2 && !WaitForMarker(args[2])) return 9;
    return 0;
}
if (args[0] == "app-server")
{
    Process? child = null;
    if (Env("PROBE_CHILD") is { } path)
    {
        child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "sleep") { UseShellExecute = false, CreateNoWindow = true });
        File.WriteAllText(path, child!.Id.ToString());
    }
    while (Console.ReadLine() is { } line)
    {
        if (Env("PROBE_BLOCKED") == "true") Thread.Sleep(15000);
        var request = JsonNode.Parse(line)!;
        if (request["id"] == null) continue;
        var models = (Env("MODELS") ?? "fake,gpt-6.2-sol,gpt-6.2-astra,gpt-6.1-sol,gpt-6-luna").Split(',');
        var offset = int.Parse(request["params"]?["cursor"]?.ToString() ?? "0");
        var limit = (int?)request["params"]?["limit"] ?? models.Length;
        object response = request["method"]!.ToString() switch
        {
            "initialize" => new { userAgent = "fake-codex" },
            "account/read" => new { account = new { type = "chatgpt", planType = Env("PLAN") ?? "plus" } },
            "account/rateLimits/read" => new { rateLimits = JsonNode.Parse(Env("LIMITS") ?? "null") },
            "model/list" => new
            {
                data = models.Skip(offset).Take(limit).Select(model => new
                {
                    model,
                    supportedReasoningEfforts =
                new[] { "low", "medium", "high", "xhigh", "max" }.Select(reasoningEffort => new { reasoningEffort })
                }),
                nextCursor = offset + limit < models.Length ? (offset + limit).ToString() : null
            },
            _ => throw new InvalidDataException("Unexpected probe request")
        };
        Emit(new { id = request["id"], result = response });
    }
    child?.WaitForExit();
    return 0;
}

var prompt = Env("CLOSE_INPUT") == "true" ? "" : Console.In.ReadToEnd();
var repo = Path.GetFullPath(Option("-C"));
var schemaPath = Option("--output-schema");
var resultPath = Option("-o");
var resumeThreadId = Option("resume");
var callKind = args.Contains("review") ? "review" : resumeThreadId.Length > 0 ? "resume" : "exec";
var phase = schemaPath.EndsWith("architecture-orientation-v1.schema.json") ? "orientation"
    : prompt.Contains("Assess whether the overall evidenced task is fulfilled") ? "completion" : "";
if (Env("LOG") is { } log)
    File.AppendAllText(log, JsonSerializer.Serialize(new { arguments = args, prompt, phase, schemaPath, resultPath, callKind, resumeThreadId }) + "\n");

var plan = new JsonObject();
if (Env("INVOCATION_SEQUENCE") is { } sequence)
{
    var queue = JsonNode.Parse(File.ReadAllText(sequence))!.AsArray();
    if (phase == "" || queue.FirstOrDefault()?["phase"]?.ToString() == phase)
    {
        if (queue.Count == 0) throw new InvalidOperationException("Unexpected call: " + callKind + " " + schemaPath);
        plan = queue[0]!.AsObject();
        queue.RemoveAt(0);
        File.WriteAllText(sequence, queue.ToJsonString());
    }
}
var result = plan["result"]?.ToString() ?? Env("RESULT") ?? phase switch
{
    "orientation" => """{"schemaVersion":"1.0","goal":{"statement":"Meet the repository contract.","sources":["README.txt and branch commits"],"uncertainties":[]},"orders":[]}""",
    "completion" => """{"schemaVersion":"2.0","accept":true,"summary":"The overall task is fulfilled.","feedback":[],"commitMessage":{"subject":"","rationale":"","changes":[]},"newOrders":[],"workOutcomes":[],"goalComplete":true}""",
    _ when schemaPath.EndsWith("architecture-advice-v3.schema.json") => """{"schemaVersion":"3.0","summary":"Repair","approach":"Correct the fixture","steps":[],"considerations":[],"orders":[],"selectedWorkIds":[]}""",
    _ when schemaPath.EndsWith("critic-v2.schema.json") => """{"schemaVersion":"2.0","reviewerFeedback":"Review evidence.","architectFeedback":"Check sources.","fixerFeedback":"Confirm tests."}""",
    _ => "No findings."
};
if (plan["mutations"] is JsonArray changes)
{
    foreach (var change in changes)
    {
        var path = Path.GetFullPath(change!["path"]!.ToString(), repo);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(repo) + Path.DirectorySeparatorChar, StringComparison.Ordinal))
            throw new InvalidDataException("Mutation outside fixture");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if ((bool?)change["delete"] == true) File.Delete(path);
        else if ((bool?)change["append"] == true) File.AppendAllText(path, change["content"]?.ToString());
        else File.WriteAllText(path, change["content"]?.ToString());
    }
}
if (callKind != "review" && (bool?)plan["emitThread"] != false)
    Emit(new { type = "thread.started", thread_id = plan["threadId"]?.ToString() ?? (resumeThreadId.Length > 0 ? resumeThreadId : "fixture-" + Path.GetFileName(schemaPath)) });
foreach (var e in plan["rawEvents"]?.AsArray() ?? []) Console.WriteLine(e);
foreach (var cmd in plan["commands"]?.AsArray() ?? [])
{
    Emit(new { type = "item.started", item = new { id = "cmd", type = "command_execution", command = cmd!["command"] } });
    Thread.Sleep((int?)cmd["delayMs"] ?? 0);
    Emit(new
    {
        type = "item.completed",
        item = new
        {
            id = "cmd",
            type = "command_execution",
            command = cmd["command"],
            exit_code = cmd["exitCode"],
            aggregated_output = cmd["output"],
            status = "completed"
        }
    });
}
if ((plan["stderr"]?.ToString() ?? Env("STDERR")) is { } error) Console.Error.WriteLine(error);
if (plan["childPidPath"]?.ToString() is { } childFile)
{
    using var sleeper = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "sleep") { UseShellExecute = false, CreateNoWindow = true });
    File.WriteAllText(childFile, sleeper!.Id.ToString());
}
if (plan["signalPath"]?.ToString() is { } signal) File.WriteAllText(signal, "ready\n");
if (plan["waitForPath"]?.ToString() is { } wait && !WaitForMarker(wait)) return 9;
Thread.Sleep((int?)plan["hangMs"] ?? 0);
if (callKind == "review") Console.Out.Write(result);
else if (plan["failure"] is { } failure) Emit(new { type = "turn.failed", error = new { message = failure.ToString() } });
else
{
    if (resultPath != "" && (bool?)plan["skipResult"] != true) File.WriteAllText(resultPath, result);
    Emit(new { type = "item.completed", item = new { id = "agent", type = "agent_message", text = result } });
    Emit(new { type = "turn.completed", usage = new { input_tokens = 17, cached_input_tokens = 5, output_tokens = 9 } });
}
return (int?)plan["exitCode"] ?? int.Parse(Env("EXIT_CODE") ?? "0");
