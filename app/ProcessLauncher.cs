using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReviewLoop;

internal sealed record ModelLimit(double UsedPercent, long? ResetsAt);
internal sealed record ModelProbe(Dictionary<string, string[]> Catalog, string Plan, ModelLimit[] Limits);

internal static partial class CodexClient
{
    internal static string? Find(string name)
    {
        foreach (var directory in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(Path.PathSeparator))
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            var path = Path.Join(directory.Trim('"'), name);
            if (!File.Exists(path)) continue;
            if (!OperatingSystem.IsWindows() && (File.GetUnixFileMode(path) &
                (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) == 0) continue;
            return Path.GetFullPath(path);
        }
        return null;
    }

    internal static string Resolve(string path = "")
    {
        if (!string.IsNullOrWhiteSpace(path))
            return File.Exists(path) ? Path.GetFullPath(path) : throw new FileNotFoundException("Missing Codex launcher.", path);
        var executable = OperatingSystem.IsWindows()
            ? (Find("pwsh.exe") != null ? Find("codex.ps1") : null) ?? Find("codex.exe") ?? Find("codex.cmd")
            : Find("codex");
        return executable ?? throw new FileNotFoundException(
            "The local Codex CLI could not be found. Install Codex and sign in, or specify --codex-path PATH.");
    }

    static string Compact(string path, string directory)
    {
        path = Path.GetFullPath(path);
        if (directory.Length == 0) return path;
        var relative = Path.GetRelativePath(directory, path);
        return relative.Length < path.Length ? relative : path;
    }

    internal static ProcessStartInfo Launcher(string executable, IEnumerable<string> arguments, string directory = "", bool clearHelpers = true)
    {
        var info = new ProcessStartInfo(executable) { WorkingDirectory = directory };
        var extension = Path.GetExtension(executable).ToLowerInvariant();
        if (extension == ".ps1")
        {
            info.FileName = Find(OperatingSystem.IsWindows() ? "pwsh.exe" : "pwsh")
                ?? throw new FileNotFoundException("The selected PowerShell launcher needs pwsh. Select a native Codex executable or install pwsh.");
            foreach (var arg in new[] { "-nop", "-noni", "-ep", "Bypass", "-f", Compact(executable, directory) })
                info.ArgumentList.Add(arg);
        }
        else if (OperatingSystem.IsWindows() && extension is ".cmd" or ".bat")
        {
            var npm = Path.Join(Path.GetDirectoryName(executable), "node_modules/@openai/codex/bin/codex.js");
            if (clearHelpers && extension == ".cmd" && File.Exists(npm))
            {
                info.FileName = Find("node.exe") ?? throw new FileNotFoundException("The npm Codex launcher needs node.exe.");
                info.ArgumentList.Add(npm);
            }
            else
            {
                // Arbitrary cmd launchers cannot safely carry metacharacters or
                // environment expansion in developer instructions.
                var args = arguments.Prepend(executable).ToArray();
                if (args.Any(a => a.IndexOfAny(['%', '!', '&', '|', '>', '<', '^', '\r', '\n']) >= 0))
                    throw new ArgumentException("This invocation needs a native or npm Codex launcher to preserve arguments.");
                info.FileName = Environment.GetEnvironmentVariable("ComSpec") ?? throw new FileNotFoundException("Missing ComSpec.");
                info.Arguments = "/d /s /v:off /c \"" + string.Join(' ', args.Select(a => "\"" + a.Replace("\"", "\\\"") + "\"")) + "\"";
                arguments = [];
            }
        }
        foreach (var arg in arguments) info.ArgumentList.Add(arg);
        if (clearHelpers)
            foreach (var key in new[] { "RIPGREP_CONFIG_PATH", "GIT_EXTERNAL_DIFF", "GIT_PAGER", "PAGER",
                "GIT_EDITOR", "GIT_SEQUENCE_EDITOR", "GIT_ASKPASS", "SSH_ASKPASS" }) info.Environment.Remove(key);
        ProcessRunner.Configure(info);
        return info;
    }

    internal static ModelProbe Probe(string executable, bool readPlan = false, CancellationToken token = default)
    {
        token.ThrowIfCancellationRequested();
        var info = Launcher(Resolve(executable), ["app-server", "--listen", "stdio://"]);
        using var process = Process.Start(info) ?? throw new InvalidOperationException("Cannot start Codex model preflight.");
        try
        {
            // Both streams can contain account identifiers. Only return the
            // model catalog and optional non-identifying subscription metadata.
            _ = process.StandardError.BaseStream.CopyToAsync(Stream.Null);
            process.StandardInput.AutoFlush = true;
            return ReadProbe(process, readPlan, token).GetAwaiter().GetResult();
        }
        finally
        {
            try { process.StandardInput.Close(); } catch (IOException) { }
            if (token.IsCancellationRequested || !process.WaitForExit(1000)) ProcessRunner.Stop(process);
        }
    }

    static async Task<ModelProbe> ReadProbe(Process process, bool readPlan, CancellationToken token)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeout.CancelAfter(TimeSpan.FromSeconds(15));
        int id = 0;
        async Task<JsonObject> Request(string method, object parameters)
        {
            id++;
            var json = JsonSerializer.Serialize(new { id, method, @params = parameters });
            try
            {
                await process.StandardInput.WriteLineAsync(json.AsMemory(), timeout.Token).ConfigureAwait(false);
                // A redirected pipe may be backed by a synchronous OS handle.
                // The caller must be able to stop the child even if it never writes.
                while (await process.StandardOutput.ReadLineAsync().WaitAsync(timeout.Token).ConfigureAwait(false) is { } line)
                {
                    timeout.Token.ThrowIfCancellationRequested();
                    JsonObject? response;
                    try { response = JsonNode.Parse(line, documentOptions: ProcessEvents.Strict) as JsonObject; }
                    catch (JsonException) { continue; }
                    if (response == null || response["id"]?.ToString() != id.ToString()) continue;
                    if (response.ContainsKey("error") || response["result"] is not JsonObject result)
                        throw new InvalidDataException($"Codex rejected the {method} request.");
                    return result;
                }
            }
            catch (OperationCanceledException) when (!token.IsCancellationRequested) { }
            throw new TimeoutException($"Codex did not answer {method} before the model preflight deadline.");
        }

        await Request("initialize", new { clientInfo = new { name = "codex_review_loop", version = "1" } }).ConfigureAwait(false);
        await process.StandardInput.WriteLineAsync("""{"method":"initialized"}""".AsMemory(), timeout.Token).ConfigureAwait(false);
        var catalog = new Dictionary<string, string[]>(StringComparer.Ordinal);
        string? cursor = null;
        do
        {
            var page = await Request("model/list", new { limit = 100, includeHidden = true, cursor }).ConfigureAwait(false);
            foreach (var entry in page["data"]?.AsArray() ?? [])
            {
                if (entry?["model"] is not JsonValue idValue || !idValue.TryGetValue<string>(out var name) || name.Length == 0) continue;
                catalog[name] = (entry["supportedReasoningEfforts"]?.AsArray() ?? [])
                    .Select(v => v?["reasoningEffort"]?.ToString()).OfType<string>().ToArray();
            }
            cursor = page["nextCursor"]?.GetValue<string>();
        } while (!string.IsNullOrEmpty(cursor));
        if (catalog.Count == 0) throw new InvalidDataException("Codex returned an empty model catalog.");

        var limits = new List<ModelLimit>();
        string plan = "";
        timeout.CancelAfter(TimeSpan.FromMilliseconds(2500));
        try
        {
            if (readPlan)
            {
                var response = await Request("account/read", new { refreshToken = false }).ConfigureAwait(false);
                if (response["account"] is JsonObject account && account["type"]?.ToString() == "chatgpt")
                    plan = account["planType"]?.GetValue<string>() ?? "";
            }
            var rates = await Request("account/rateLimits/read", new { }).ConfigureAwait(false);
            foreach (var window in new[] { "primary", "secondary" })
                if (rates["rateLimits"]?[window] is JsonObject period && period["usedPercent"] != null)
                    limits.Add(new ModelLimit(period["usedPercent"]!.GetValue<double>(), (long?)period["resetsAt"]));
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or InvalidDataException or TimeoutException or JsonException or FormatException)
        {
            // The catalog is authoritative even when optional account data is unavailable.
        }
        token.ThrowIfCancellationRequested();
        return new ModelProbe(catalog, plan, limits.ToArray());
    }
}
