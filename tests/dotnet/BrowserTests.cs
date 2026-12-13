using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Playwright;
using Xunit;

namespace ReviewLoop.Tests;

public sealed class DashboardContracts
{
    [Fact]
    public void TranslationsCoverTheSameMessagesAndPreserveFormatting()
    {
        static string[] Slots(string value) =>
            Regex.Matches(value, @"\{\d+\}").Select(m => m.Value).Order().ToArray();
        string[]? keys = null;
        foreach (var language in new[] { "de", "es", "fr", "it", "pt" })
        {
            using var stream = typeof(Dashboard).Assembly.GetManifestResourceStream($"ReviewLoop.www.{language}.json");
            Assert.NotNull(stream);
            using var document = JsonDocument.Parse(stream, new() { AllowDuplicateProperties = false });
            var catalog = document.RootElement;
            var current = catalog.EnumerateObject().Select(p => p.Name).Order().ToArray();
            keys ??= current;
            Assert.Equal(keys, current);
            foreach (var entry in catalog.EnumerateObject())
            {
                var value = entry.Value.GetString();
                Assert.False(string.IsNullOrWhiteSpace(value), $"{language}: {entry.Name}");
                Assert.Equal(Slots(entry.Name), Slots(value));
            }
            Assert.NotEqual(catalog.GetProperty("{0} changed file").GetString(),
                catalog.GetProperty("{0} changed files").GetString());
        }
    }
}

internal static class BrowserTests
{
    internal static Task<IBrowser> Open(IPlaywright driver) => driver.Chromium.LaunchAsync(new()
    {
        Channel = Environment.GetEnvironmentVariable("REVIEWLOOP_BROWSER_CHANNEL") ??
            (OperatingSystem.IsWindows() ? "msedge" : null),
        Headless = true
    });

    internal static async Task<(string File, string Origin, int Pid)> Ticket(Process server)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(25));
        int pid = 0;
        string? origin = null;
        while (await server.StandardOutput.ReadLineAsync(deadline.Token) is { } line)
        {
            if (int.TryParse(line, out int number)) pid = number;
            if (line.StartsWith("ReviewLoop ") && Uri.TryCreate(line.Split(' ')[^1], UriKind.Absolute, out var address))
            {
                Assert.Equal("http", address.Scheme);
                Assert.Equal("127.0.0.1", address.Host);
                origin = address.GetLeftPart(UriPartial.Authority);
            }
            const string prefix = "Open this private file in your browser: ";
            if (line.StartsWith(prefix))
            {
                Assert.NotNull(origin);
                _ = server.StandardOutput.BaseStream.CopyToAsync(Stream.Null);
                return (line[prefix.Length..], origin, pid);
            }
        }
        throw new InvalidOperationException("The private dashboard launcher was not created.");
    }

    internal static async Task Intervene(string exe, string home, string id, bool release)
    {
        var info = new ProcessStartInfo(exe) { ArgumentList = { "ui", "--no-browser" } };
        Fixture.EnvironmentFor(info, home);
        ProcessRunner.Configure(info);
        using var server = Process.Start(info)!;
        _ = server.StandardError.BaseStream.CopyToAsync(Stream.Null);
        server.StandardInput.Close();
        string? launcher = null;
        try
        {
            var ticket = await Ticket(server);
            launcher = ticket.File;
            using var driver = await Playwright.CreateAsync();
            await using var browser = await Open(driver);
            var page = await browser.NewPageAsync(new() { Locale = release ? "fr-CA" : "en-US", ViewportSize = new() { Width = 1250, Height = 800 } });
            var errors = new ConcurrentQueue<string>();
            page.PageError += (_, error) => errors.Enqueue(error);
            page.SetDefaultTimeout(11000);
            async Task Capture(string suffix)
            {
                if (Environment.GetEnvironmentVariable("REVIEWLOOP_SCREENSHOT") is { Length: > 0 } path)
                    await page.ScreenshotAsync(new() { Path = Path.ChangeExtension(path, suffix + ".png"), FullPage = suffix != "pause" });
            }
            async Task Tab(string name) =>
                await page.GetByRole(AriaRole.Button, new() { Name = name, Exact = true }).ClickAsync();
            var file = new Uri(launcher).AbsoluteUri;
            await page.GotoAsync(file);
            await page.Locator("#detail").WaitForAsync();
            Assert.Equal(ticket.Origin, new Uri(page.Url).GetLeftPart(UriPartial.Authority));
            var runs = ticket.Origin + "/api/runs";
            Assert.Equal(403, (await page.APIRequest.GetAsync(runs)).Status);
            var key = await page.EvaluateAsync<string>("sessionStorage.getItem('key')");
            var headers = new Dictionary<string, string> { ["X-ReviewLoop"] = key, ["Origin"] = ticket.Origin };
            async Task Choose(string choice, string expected)
            {
                await page.Locator("#language").SelectOptionAsync(choice);
                await page.Locator($"html[lang='{expected}'] #language:enabled").WaitForAsync();
                Assert.Empty(await page.Locator("#language-error").InnerTextAsync());
            }
            if (release)
            {
                // A new server and French browser still use the user's saved choice.
                Assert.Equal("de", await page.Locator("#language").InputValueAsync());
                Assert.Contains("Freigeben", await page.Locator("#resume").InnerTextAsync());
                await Choose("auto", "fr");
                Assert.Equal("En pause", await page.Locator("#state").InnerTextAsync());
                Assert.Contains("Reprendre", await page.Locator("#resume").InnerTextAsync(), StringComparison.OrdinalIgnoreCase);
                await Choose("en", "en");
                Assert.Equal(1, await page.Locator("#runs button").CountAsync());
                await page.GetByText("Inspect the accepted patch").First.WaitForAsync();
                Assert.Contains("Release", await page.Locator("#resume").InnerTextAsync());
                await Capture("paused");
                await Tab("Tests");
                await page.GetByText("Targeted test · Passed").First.WaitForAsync();
                Assert.Contains("gate-", await page.Locator(".evidence select").InputValueAsync());
                await page.Locator("#panel .box pre").Filter(new() { HasNotText = "Loading" }).WaitForAsync();
                Assert.DoesNotContain("unavailable", await page.Locator("#panel .box pre").InnerTextAsync());
                await Tab("Overview");
                var denied = await page.APIRequest.PostAsync($"{ticket.Origin}/api/run/{id}/actions", new()
                {
                    Headers = headers,
                    DataObject = new { action = "resume", message = "", target = (string?)null }
                });
                Assert.Equal(409, denied.Status);
                Assert.Contains("stalePause", await denied.TextAsync());
                await Choose("it", "it");
                // Cancelling the confirmation must not start a worker.
                var accept = false;
                page.Dialog += (_, dialog) => _ = accept ? dialog.AcceptAsync() : dialog.DismissAsync();
                await page.Locator("#resume").ClickAsync();
                Assert.Empty(await page.Locator("#notice").InnerTextAsync());
                accept = true;
                var accepted = await page.RunAndWaitForResponseAsync(() => page.Locator("#resume").ClickAsync(),
                    $"{ticket.Origin}/api/run/{id}/actions");
                Assert.Equal(202, accepted.Status);
                await Choose("en", "en");
                await page.Locator("#empty").WaitForAsync(new() { Timeout = 65000 });
                await page.Locator("#state").Filter(new() { HasText = "Completed" }).WaitForAsync();
                Assert.True(await page.Locator("#control").IsHiddenAsync());
                Assert.Empty(await page.Locator("#notice").InnerTextAsync());
                Assert.DoesNotContain("schemaVersion", await page.Locator("#panel").InnerTextAsync());
                await Capture("finished");
            }
            else
            {
                Assert.Equal("auto", await page.Locator("#language").InputValueAsync());
                Assert.Equal(403, (await page.APIRequest.PostAsync(ticket.Origin + "/api/language",
                    new() { DataObject = new { language = "de" } })).Status);
                Assert.Equal(400, (await page.APIRequest.PostAsync(ticket.Origin + "/api/language",
                    new() { Headers = headers, DataObject = new { language = "invalid" } })).Status);
                Assert.Equal("de", await page.EvaluateAsync<string>("preferred(['de-CH'])"));
                Assert.Equal("fr", await page.EvaluateAsync<string>("preferred(['nl-NL','fr-CA','en'])"));
                Assert.Equal("pt", await page.EvaluateAsync<string>("preferred(['pt-BR'])"));
                Assert.Equal("en", await page.EvaluateAsync<string>("preferred(['ja-JP'])"));
                headers["Origin"] = "https://example.invalid";
                Assert.Equal(403, (await page.APIRequest.GetAsync(runs, new() { Headers = headers })).Status);
                var other = await browser.NewPageAsync();
                var replay = await other.RunAndWaitForResponseAsync(() => other.GotoAsync(file),
                    ticket.Origin + "/open", new() { Timeout = 8000 });
                Assert.Equal(403, replay.Status);
                await other.CloseAsync();
                Assert.Equal(2, await page.Locator("#runs button").CountAsync());
                Assert.Equal(2, await page.Locator("#runs .context").CountAsync());
                await page.Locator($"#runs button:not([data-id='{id}'])").ClickAsync();
                await page.Locator("#detail").WaitForAsync();
                await page.Locator("#control").ClickAsync();
                await page.Locator("#message").FillAsync("For the other project only");
                await page.Keyboard.PressAsync("Escape");
                await page.Locator("#runs button").Filter(new() { HasText = id[..7] }).ClickAsync();
                await page.Locator("#detail").WaitForAsync();
                Assert.Equal("résumé repo", (await page.Locator("#title").InnerTextAsync()).Normalize());
                Assert.Contains("Targeted regression test", await page.Locator(".checkpoint").InnerTextAsync());
                Assert.Equal("1", await page.Locator(".finding strong").InnerTextAsync());
                await Tab("Roles");
                await page.Locator("#control").ClickAsync();
                await page.Locator("#message").FillAsync("Keep this draft");
                await page.Keyboard.PressAsync("Escape");
                foreach (var (language, title) in new[] { ("de", "Rollen"), ("fr", "Rôles"), ("it", "Ruoli"),
                    ("pt", "Funções"), ("es", "Roles"), ("en", "Roles") })
                {
                    await Choose(language, language);
                    Assert.Equal(title, await page.Locator("#tabs [aria-pressed=true]").InnerTextAsync());
                    Assert.Equal(id, await page.Locator("#runs [aria-current=true]").GetAttributeAsync("data-id"));
                    await page.SetViewportSizeAsync(320, 844);
                    Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
                    await page.SetViewportSizeAsync(1250, 800);
                }
                await page.Locator("#control").ClickAsync();
                Assert.Equal("Keep this draft", await page.Locator("#message").InputValueAsync());
                await page.Locator("#message").FillAsync("");
                await page.Keyboard.PressAsync("Escape");
                await Tab("Overview");
                await Choose("de", "de");
                Assert.Equal("1 geänderte Datei", await page.EvaluateAsync<string>("t('{0} changed file', 1)"));
                Assert.Equal("2 geänderte Dateien", await page.EvaluateAsync<string>("t('{0} changed files', 2)"));
                foreach (var (mode, message) in new[] {
                    ("message", "REVIEWER_OBSERVATION"), ("reassess", "ARCHITECT_OBSERVATION"), ("critic", "CRITIC_OBSERVATION") })
                {
                    await page.Locator("#control").ClickAsync();
                    Assert.Empty(await page.Locator("#message").InputValueAsync());
                    await page.Locator("#action").SelectOptionAsync(mode);
                    Assert.Equal(mode == "message", await page.Locator("#recipients").IsVisibleAsync());
                    await page.Locator("#message").FillAsync(message);
                    if (mode == "message")
                    {
                        await page.Locator("input[value=Architect]").UncheckAsync();
                        await page.Locator("#send").ClickAsync();
                        Assert.Contains("Empfänger", await page.Locator("#error").InnerTextAsync());
                        await page.Locator("input[value=Reviewer]").CheckAsync();
                    }
                    await page.Locator("#send").ClickAsync();
                    await page.Locator("#dialog").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
                    await page.Locator("#panel").Filter(new() { HasText = message }).WaitForAsync();
                }
                await Choose("auto", "en");
                await Capture("desktop");
                await page.Locator("#guide").ClickAsync();
                await page.Locator("#help").WaitForAsync();
                await page.Keyboard.PressAsync("Escape");
                await page.Locator(".trail .done button").Last.ClickAsync();
                await page.Locator("details[open] pre").First.WaitForAsync();
                Assert.True(await page.Locator("meter").CountAsync() >= 3);
                await page.Locator("details[open] summary").ClickAsync();
                await Capture("roles");
                foreach (var section in new[] { "Goal", "Findings", "Roles", "Changes", "Tests", "Interventions", "Diagnostics" })
                {
                    await Tab(section);
                    if (section == "Changes") await page.GetByText("corrected").First.WaitForAsync();
                    if (section == "Interventions") await page.GetByText("REVIEWER_OBSERVATION").First.WaitForAsync();
                }
                await Tab("Overview");
                foreach (int width in new[] { 1024, 768, 320, 390 })
                {
                    await page.SetViewportSizeAsync(width, 844);
                    Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
                }
                await Capture("mobile");
                await page.Locator("#pause").ClickAsync();
                Assert.Equal("pause", await page.Locator("#action").InputValueAsync());
                await page.Locator("#at").SelectOptionAsync("BeforeCommit");
                await page.Locator("#message").FillAsync("Inspect the accepted patch");
                await Capture("pause");
                await page.Locator("#send").ClickAsync();
                await page.Locator("#dialog").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
                Assert.Contains("published", await page.Locator("#notice").InnerTextAsync());
                await page.Locator("#attention").Filter(new() { HasText = "Pause requested" }).WaitForAsync();
                Assert.True(await page.Locator("#pause").IsDisabledAsync());
                await Choose("de", "de");
                Assert.Contains("Pause angefordert", await page.Locator("#attention").InnerTextAsync());
                Assert.True(await page.Locator("#pause").IsDisabledAsync());
            }
            Assert.Empty(errors);
        }
        finally
        {
            ProcessRunner.Stop(server);
            // Forced termination does not execute the server's launcher cleanup.
            if (launcher != null && File.Exists(launcher))
            {
                var file = new FileInfo(launcher);
                Assert.Equal("open.html", file.Name);
                Assert.StartsWith("reviewloop-", file.Directory!.Name);
                Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetTempPath()), file.Directory.Parent!.FullName);
                Assert.Null(file.Directory.LinkTarget);
                file.Delete();
                file.Directory.Delete();
            }
        }
    }
}

public sealed class WslDashboardTests
{
    sealed class WslFactAttribute : FactAttribute
    {
        public WslFactAttribute()
        {
            if (!OperatingSystem.IsWindows() ||
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REVIEWLOOP_WSL_EXECUTABLE")) ||
                string.IsNullOrEmpty(Environment.GetEnvironmentVariable("REVIEWLOOP_WSL_DISTRO")))
                Skip = "Set REVIEWLOOP_WSL_EXECUTABLE and REVIEWLOOP_WSL_DISTRO on Windows to check the published Linux dashboard.";
        }
    }

    [WslFact]
    public async Task WindowsBrowserAuthenticatesToLinuxServer()
    {
        var distro = Environment.GetEnvironmentVariable("REVIEWLOOP_WSL_DISTRO")!;
        var executable = Path.GetFullPath(Environment.GetEnvironmentVariable("REVIEWLOOP_WSL_EXECUTABLE")!);
        ProcessStartInfo Command(params string[] args) =>
            CodexClient.Launcher("wsl.exe", ["-d", distro, "--cd", "/tmp", "--exec", .. args], clearHelpers: false);
        string Wsl(params string[] args)
        {
            var result = ProcessRunner.Run(Command(args), "", "", 15);
            Assert.True(result.ExitCode == 0, result.Stderr);
            return result.Stdout.Trim();
        }

        string linux = Wsl("wslpath", "-u", executable);
        using var server = Process.Start(Command("timeout", "-s", "INT", "-k", "5", "60", "sh", "-c",
            "echo $$; export REVIEWLOOP_HOME=/tmp/rl-empty-$$; exec \"$1\" ui --no-browser", "sh", linux))!;
        _ = server.StandardError.BaseStream.CopyToAsync(Stream.Null);
        server.StandardInput.Close();
        int pid = 0;
        try
        {
            var ticket = await BrowserTests.Ticket(server);
            pid = ticket.Pid;
            Assert.True(pid > 0);
            string launcher = Wsl("wslpath", "-w", ticket.File);
            using var driver = await Playwright.CreateAsync();
            await using var browser = await BrowserTests.Open(driver);
            var page = await browser.NewPageAsync(new() { Locale = "en-US" });
            // Wait for WSL localhost forwarding without prematurely using the ticket.
            var clock = Stopwatch.StartNew();
            while (true)
            {
                try
                {
                    var response = await page.APIRequest.GetAsync(ticket.Origin, new() { Timeout = 1500, MaxRedirects = 0 });
                    Assert.Equal(200, response.Status);
                    Assert.Contains("ReviewLoop", await response.TextAsync());
                    break;
                }
                catch (PlaywrightException) when (clock.Elapsed.TotalSeconds < 15) { await Task.Delay(250); }
            }
            await page.GotoAsync(new Uri(launcher).AbsoluteUri);
            await page.Locator("#connection").Filter(new() { HasText = "Local" }).WaitForAsync(new() { Timeout = 15000 });
            Assert.Equal("0", await page.Locator("#count").InnerTextAsync());
            Assert.Contains("reviewloop run --repo .", await page.Locator("#empty").InnerTextAsync());
            Assert.Equal(ticket.Origin, new Uri(page.Url).GetLeftPart(UriPartial.Authority));
        }
        finally
        {
            try
            {
                if (pid > 0 && !server.HasExited)
                    Wsl("sh", "-c", "if [ \"$(readlink /proc/$1/exe)\" = \"$2\" ]; then kill -INT \"$1\"; fi", "sh", pid.ToString(), linux);
                await server.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            }
            finally { ProcessRunner.Stop(server); }
        }
        Assert.Equal(0, server.ExitCode);
    }
}
