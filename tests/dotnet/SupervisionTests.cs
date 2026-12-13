using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public class SupervisionTests
{
    [Fact]
    public async Task TwoWorkersAndProtectedRelease()
    {
        bool browser = Environment.GetEnvironmentVariable("REVIEWLOOP_BROWSER") == "1";
        if (browser && !OperatingSystem.IsWindows() && Environment.GetEnvironmentVariable("CI") == "true")
            Assert.Equal(0, Microsoft.Playwright.Program.Main(["install", "chromium"]));
        using var f = new Fixture();
        using var other = new Fixture(f.Home);
        f.Queue(Finding, Advice, f.Repair(true, "corrected"), Accept, new { }, Clean);
        other.Configure(wait: true);
        other.Queue(Clean);
        var first = f.Cli(5, f.Options);
        var second = other.Cli(0, [.. other.Options, "--json"]);
        string id = "";
        try
        {
            await Wait(f.Test, first);
            await Wait(other.Gate, second);
            var active = JsonNode.Parse(await f.Cli(0, "list"))!.AsArray();
            Assert.Equal(2, active.Count);
            var selected = active.Single(r => Profiles.MatchesRepository(f.Repo, r.Text("repo")))!;
            Assert.True(selected.Flag("processAlive"));
            id = selected.Text("id");
            if (browser) await BrowserTests.Intervene(Exe, f.Home, id, false);
            else
            {
                await f.Cli(0, "message", id, "Reviewer", "REVIEWER_OBSERVATION");
                await f.Cli(0, "reassess", id, "ARCHITECT_OBSERVATION");
                await f.Cli(0, "critic", id, "CRITIC_OBSERVATION");
                await f.Cli(0, "pause", id, "BeforeCommit", "Inspect the accepted patch");
            }
            var live = JsonNode.Parse(await f.Cli(0, "status", id))!;
            Assert.Equal("held", live["Observed"].Text("RepositoryLease"));
            Assert.Equal(4, live.Array("Requests").Count);
            await Task.Delay(3500);
            File.WriteAllText(f.Signal, "ok");
            var monitor = await first;
            Assert.Matches("Operator: .*published.*REVIEWER_OBSERVATION", monitor);
            Assert.Matches("Operator: .*pause reached.*Inspect the accepted patch", monitor);
        }
        finally
        {
            File.WriteAllText(other.Signal, "ok");
            File.WriteAllText(f.Signal, "ok");
            // Preserve a failure in the test body while waiting for both workers to exit.
            try { await Task.WhenAll(first, second); }
            catch { /* Both results are asserted below on the success path. */ }
        }
        await first;
        var done = JsonNode.Parse(await second)!;
        Assert.Equal("completed", done.Text("Status"));
        Assert.Empty(Runs.Read(done.Text("StatePath"))["Operator"]!.Array("Requests"));
        other.Drained();
        var paused = JsonNode.Parse(await f.Cli(0, "list"))!.AsArray().Single()!;
        Assert.Equal(id, paused.Text("id"));
        Assert.Equal("verified", paused.Text("stage"));
        Assert.Equal("paused", paused.Text("status"));
        Assert.False(paused.Flag("processAlive"));
        var pause = paused.Text("pauseId");
        Assert.True(Guid.TryParse(pause, out _));
        var status = JsonNode.Parse(await f.Cli(0, "status", id))!;
        Assert.Equal("free", status["Observed"].Text("RepositoryLease"));
        Assert.Equal("BeforeCommit", status["Saved"]!["Pause"].Text("At"));
        Assert.Equal(pause, status["Saved"]!["Pause"].Text("UserPauseId"));
        var calls = File.ReadAllText(f.Log);
        await f.Cli(2, "resume", id);
        await f.Run(2);
        await f.Run(2, "--new");
        await f.Cli(2, "release", id, Guid.NewGuid().ToString());
        f.Git("add", "README.txt");
        await f.Cli(2, "release", id, pause);
        Assert.Equal("README.txt", f.Git("diff", "--cached", "--name-only"));
        f.Git("restore", "--staged", "README.txt");
        Assert.Equal(calls, File.ReadAllText(f.Log));
        Assert.False(File.Exists(f.Gate));
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        Assert.Equal("README.txt", f.Git("diff", "--name-only"));
        if (browser) await BrowserTests.Intervene(Exe, f.Home, id, true);
        else await f.Cli(0, "release", id, pause);
        await f.Cli(2, "release", id, pause);
        var final = JsonNode.Parse(await f.Cli(0, "status", id))!;
        Assert.Equal("completed", final["Saved"].Text("Status"));
        Assert.Equal(status["Saved"]!["Run"].Text("RunId"), final["Saved"]!["Run"].Text("RunId"));
        Assert.Contains("Explicit release of user pause " + pause, File.ReadAllText(Path.Join(paused.Text("root"), "terminal.log")));
        Assert.Single(File.ReadAllLines(f.Gate));
        Assert.Single(File.ReadAllLines(f.Test));
        Assert.Equal("1", f.Git("rev-list", "--count", f.Head + "..HEAD"));
        Assert.Equal("corrected", f.Git("show", "HEAD:README.txt"));
        Assert.Empty(f.Git("status", "--porcelain"));
        var work = f.Calls.Where(c => c.Text("phase") == "").ToArray();
        Assert.Equal(6, work.Length);
        Assert.Contains("ARCHITECT_OBSERVATION", work[3].Text("prompt"));
        Assert.Contains("CRITIC_OBSERVATION", work[4].Text("prompt"));
        Assert.Contains("REVIEWER_OBSERVATION", string.Join("", work[5].Strings("arguments")));
        f.Drained();
    }
}
