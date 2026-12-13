using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Playwright;
using Xunit;

namespace ReviewLoop.Tests;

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
            var page = await browser.NewPageAsync(new() { ViewportSize = new() { Width = 1250, Height = 800 } });
            var errors = new ConcurrentQueue<string>();
            page.PageError += (_, error) => errors.Enqueue(error);
            page.SetDefaultTimeout(11000);
            var file = new Uri(launcher).AbsoluteUri;
            await page.GotoAsync(file);
            await page.Locator("#detail").WaitForAsync();
            Assert.Equal(ticket.Origin, new Uri(page.Url).GetLeftPart(UriPartial.Authority));
            var runs = ticket.Origin + "/api/runs";
            Assert.Equal(403, (await page.APIRequest.GetAsync(runs)).Status);
            var key = await page.EvaluateAsync<string>("sessionStorage.getItem('key')");
            var headers = new Dictionary<string, string> { ["X-ReviewLoop"] = key, ["Origin"] = ticket.Origin };
            if (release)
            {
                Assert.Equal(1, await page.Locator("#runs button").CountAsync());
                await page.GetByText("Inspect the accepted patch").First.WaitForAsync();
                var denied = await page.APIRequest.PostAsync($"{ticket.Origin}/api/run/{id}/actions", new()
                {
                    Headers = headers,
                    DataObject = new { action = "resume", message = "", target = (string?)null }
                });
                Assert.Equal(409, denied.Status);
                // Cancelling the confirmation must not start a worker.
                var accept = false;
                page.Dialog += (_, dialog) => _ = accept ? dialog.AcceptAsync() : dialog.DismissAsync();
                await page.Locator("#resume").ClickAsync();
                Assert.Empty(await page.Locator("#notice").InnerTextAsync());
                accept = true;
                await page.Locator("#resume").ClickAsync();
                await page.Locator("#notice").Filter(new() { HasText = "Resume requested" }).WaitForAsync();
                await page.Locator("#empty").WaitForAsync(new() { Timeout = 65000 });
            }
            else
            {
                headers["Origin"] = "https://example.invalid";
                Assert.Equal(403, (await page.APIRequest.GetAsync(runs, new() { Headers = headers })).Status);
                var other = await browser.NewPageAsync();
                var replay = await other.RunAndWaitForResponseAsync(() => other.GotoAsync(file),
                    ticket.Origin + "/open", new() { Timeout = 8000 });
                Assert.Equal(403, replay.Status);
                await other.CloseAsync();
                Assert.Equal(2, await page.Locator("#runs button").CountAsync());
                await page.Locator("#runs button").Filter(new() { HasText = id[..7] }).ClickAsync();
                await page.Locator("#detail").WaitForAsync();
                Assert.Equal("résumé repo", (await page.Locator("#title").InnerTextAsync()).Normalize());
                if (Environment.GetEnvironmentVariable("REVIEWLOOP_SCREENSHOT") is { Length: > 0 } path)
                    await page.ScreenshotAsync(new() { Path = path });
                foreach (var section in new[] { "Goal", "Findings", "Roles", "Changes", "Tests", "Interventions", "Diagnostics" })
                {
                    await page.GetByRole(AriaRole.Button, new() { Name = section, Exact = true }).ClickAsync();
                    if (section == "Changes") await page.GetByText("corrected").First.WaitForAsync();
                    if (section == "Interventions") await page.GetByText("REVIEWER_OBSERVATION").First.WaitForAsync();
                }
                await page.SetViewportSizeAsync(390, 844);
                Assert.True(await page.EvaluateAsync<bool>("document.documentElement.scrollWidth <= innerWidth"));
                await page.Locator("#control").ClickAsync();
                await page.Locator("#action").SelectOptionAsync("pause");
                await page.Locator("#at").SelectOptionAsync("BeforeCommit");
                await page.Locator("#message").FillAsync("Inspect the accepted patch");
                await page.Locator("#send").ClickAsync();
                await page.Locator("#dialog").WaitForAsync(new() { State = WaitForSelectorState.Hidden });
                Assert.Contains("published", await page.Locator("#notice").InnerTextAsync());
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
            var page = await browser.NewPageAsync();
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
