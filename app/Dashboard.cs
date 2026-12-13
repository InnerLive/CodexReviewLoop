using System.Diagnostics;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace ReviewLoop;

internal static class Dashboard
{
    internal static async Task Serve(bool open)
    {
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Production"
        });
        builder.Logging.ClearProviders();
        builder.Configuration.Sources.Clear();
        builder.WebHost.ConfigureKestrel(server =>
        {
            server.Listen(IPAddress.Loopback, 0);
            server.Limits.MaxRequestBodySize = 32768;
        });
        await using var app = builder.Build();
        var ticket = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        int redeemed = 0;
        var key = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        string address = "";
        static bool Match(string? input, string expected) => input?.Length == expected.Length &&
            CryptographicOperations.FixedTimeEquals(Encoding.UTF8.GetBytes(input), Encoding.UTF8.GetBytes(expected));
        app.Use(async (context, next) =>
        {
            var req = context.Request;
            var res = context.Response;
            res.Headers.CacheControl = "no-store";
            res.Headers["X-Content-Type-Options"] = "nosniff";
            res.Headers["Referrer-Policy"] = "no-referrer";
            res.Headers["Content-Security-Policy"] =
                "default-src 'self'; frame-ancestors 'none'; object-src 'none'; base-uri 'none'; form-action 'self'";
            if (address != "http://" + req.Host.Value ||
                (req.Path.StartsWithSegments("/api") &&
                    (!Match(req.Headers["X-ReviewLoop"], key) ||
                    (req.Headers.Origin.Count != 0 && req.Headers.Origin.ToString() != address) ||
                    (req.Method != "GET" && req.Headers.Origin.ToString() != address))))
            {
                res.StatusCode = 403;
                return;
            }
            try { await next(); }
            catch (Exception ex) when (!res.HasStarted)
            {
                res.StatusCode = 409;
                await res.WriteAsJsonAsync(new
                {
                    error = ex is ArgumentException or InvalidOperationException
                    ? Safe.Text(ex.Message) : "Run data unavailable. Refresh and check the local terminal."
                });
            }
        });
        app.MapPost("/open", async (HttpRequest request) =>
        {
            if (!request.HasFormContentType || !Match((await request.ReadFormAsync())["key"], ticket)
                || Interlocked.Exchange(ref redeemed, 1) != 0)
                return Results.StatusCode(403);
            var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16));
            request.HttpContext.Response.Headers["Content-Security-Policy"] =
                $"default-src 'none'; frame-ancestors 'none'; script-src 'nonce-{nonce}'";
            return Results.Content($"<script nonce='{nonce}'>sessionStorage.setItem('key','{key}');location.replace('/')</script>", "text/html");
        });
        foreach (var (file, type) in new[] { ("index.html", "text/html"), ("app.js", "text/javascript"),
            ("views.js", "text/javascript"), ("style.css", "text/css") })
        {
            using var stream = Assembly.GetExecutingAssembly().GetManifestResourceStream("ReviewLoop.www." + file)
                ?? throw new InvalidOperationException("Missing dashboard asset " + file);
            using var content = new StreamReader(stream);
            string body = content.ReadToEnd();
            app.MapGet(file == "index.html" ? "/" : "/" + file, () => Results.Content(body, type));
        }
        app.MapGet("/api/runs", () => Runs.List().OrderByDescending(r => r.Updated).ToArray());
        app.MapGet("/api/run/{id}", (string id) => Detail(id));
        app.MapGet("/api/run/{id}/pending", (string id) =>
        {
            Runs.Get(id, out var state);
            var requests = new Operator(state).Pending();
            Safe.Clean(requests);
            return Results.Json(requests);
        });
        app.MapGet("/api/run/{id}/diff", (string id, int? offset) => Diff(Runs.Get(id), offset ?? 0));
        app.MapGet("/api/run/{id}/files/{index:int}", (string id, int index, int? offset, string? name) =>
        {
            var file = Files(Runs.Get(id)).ElementAt(index);
            if (name != null && name != Path.GetFileName(file))
                throw new InvalidOperationException("The file list changed. Refresh the selected evidence.");
            return ReadPage(file, offset ?? 0);
        });
        app.MapPost("/api/run/{id}/actions", (string id, Intervention command) =>
        {
            var run = Runs.Get(id);
            if (command.Action == "resume")
            {
                Runs.Resume(id, command.Target);
                var info = new ProcessStartInfo(Environment.ProcessPath!) { UseShellExecute = false, CreateNoWindow = true };
                if (Path.GetFileNameWithoutExtension(info.FileName) == "dotnet")
                    info.ArgumentList.Add(Path.Combine(AppContext.BaseDirectory, "reviewloop.dll"));
                info.ArgumentList.Add(string.IsNullOrEmpty(command.Target) ? "resume" : "release");
                info.ArgumentList.Add(id);
                if (!string.IsNullOrEmpty(command.Target)) info.ArgumentList.Add(Guid.Parse(command.Target).ToString());
                using var process = Process.Start(info) ?? throw new InvalidOperationException("Could not start worker.");
                return Results.Accepted();
            }
            return Results.Ok(new { requestId = Operator.Publish(run, command, true, dashboard: true) });
        });
        await app.StartAsync();
        address = app.Urls.Single();
        // Keep the session key out of URLs, history, console output and process arguments.
        string folder = Directory.CreateTempSubdirectory("reviewloop-").FullName;
        string launcher = Path.Combine(folder, "open.html");
        try
        {
            await File.WriteAllTextAsync(launcher,
                $"<!doctype html><meta name=referrer content=no-referrer><form method=post action='{address}/open'><input type=hidden name=key value='{ticket}'><button>Open ReviewLoop</button></form><script>document.forms[0].submit()</script>");
            Console.WriteLine($"ReviewLoop · {address}\nOpen this private file in your browser: {launcher}\nCtrl+C closes the dashboard only.");
            if (open)
            {
                try { Process.Start(new ProcessStartInfo(launcher) { UseShellExecute = true })?.Dispose(); }
                catch (System.ComponentModel.Win32Exception) { Console.Error.WriteLine("Open the file manually on this computer."); }
            }
            await app.WaitForShutdownAsync();
        }
        finally { File.Delete(launcher); Directory.Delete(folder); }
    }

    static object Detail(string id)
    {
        // Keep pause identity, stage and evidence on the same checkpoint.
        var run = Runs.Get(id, out var state);
        var pending = new Operator(state).Pending();
        Safe.Clean(pending);
        var findings = state["Ledger"]?["Findings"];
        var selected = new JsonObject();
        foreach (var key in new[] { "TaskContext","ArchitectWork","RoleCalls","ActiveRoleCall","ActiveCriticCall",
            "ReviewBase","ReviewBaseCommit","CurrentHead","ModelSettings","LastReview","LastFixerResult",
            "LoopCommits","Operator","ActiveFixAttempt","ActiveHostGateRecovery","PendingCommit","BlockedReason","LessonsLearned",
            "LastCommand","ActiveFindingIds","CreatedAt" })
            selected[key] = state[key]?.DeepClone();
        selected["ChangedPaths"] = state["Expected"]?["Paths"]?.DeepClone();
        selected["Findings"] = findings?.DeepClone();
        Safe.Clean(selected);
        return new { run, state = selected, pending, files = Files(run).Select(Path.GetFileName).ToArray() };
    }

    static IEnumerable<string> Files(Run run) => Directory.EnumerateFiles(run.Root)
        .Where(f => !File.GetAttributes(f).HasFlag(FileAttributes.ReparsePoint))
        .Where(f => Path.GetFileName(f) == "terminal.log" || f.EndsWith(".result.json") || f.EndsWith(".result.txt")
            || f.EndsWith(".instructions.txt") || (f.EndsWith(".txt") &&
                (Path.GetFileName(f).StartsWith("gate-", StringComparison.Ordinal) || Path.GetFileName(f).Contains("-gate-"))))
        .Order(StringComparer.Ordinal);

    static object ReadPage(string file, int offset)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        using var stream = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream);
        const int size = 24000;
        var page = new StringBuilder();
        int position = 0;
        while (reader.ReadLine() is { } line)
        {
            if (position++ < offset) continue;
            page.AppendLine(Safe.Text(line));
            if (page.Length >= size) break;
        }
        return new { text = page.ToString(), next = reader.EndOfStream ? -1 : position };
    }

    static async Task<object> Diff(Run run, int offset)
    {
        if (offset < 0) throw new ArgumentOutOfRangeException(nameof(offset));
        var hash = Runs.Read(Runs.Load(run.Id).Path)["ReviewBaseCommit"]?.ToString();
        if (hash?.Length is not (40 or 64) || !hash.All(char.IsAsciiHexDigit))
            throw new InvalidDataException("Invalid review base.");
        var start = new ProcessStartInfo("git")
        {
            WorkingDirectory = run.Repo,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8
        };
        foreach (var arg in new[] { "--no-optional-locks", "diff", "--no-ext-diff", "--no-textconv", "--no-color", hash, "--" })
            start.ArgumentList.Add(arg);
        using var process = Process.Start(start)!;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        try
        {
            var errors = process.StandardError.ReadToEndAsync(timeout.Token);
            var result = new StringBuilder();
            int position = 0;
            while (await process.StandardOutput.ReadLineAsync(timeout.Token) is { } line)
            {
                if (position < offset) { position++; continue; }
                if (result.Length >= 48000) return new { text = result.ToString(), next = position };
                result.AppendLine(Safe.Text(line));
                position++;
            }
            await process.WaitForExitAsync(timeout.Token);
            await errors;
            if (process.ExitCode != 0) throw new IOException("Diff unavailable.");
            return new { text = result.ToString(), next = -1 };
        }
        finally { if (!process.HasExited) process.Kill(true); }
    }
}
