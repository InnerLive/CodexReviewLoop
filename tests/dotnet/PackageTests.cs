using System.Diagnostics;
using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;
using static ReviewLoop.Tests.Fixture;

namespace ReviewLoop.Tests;

public class PackageTests
{
    [Fact]
    public async Task InstallAndMigrateWithoutPowerShell()
    {
        using var f = new Fixture();
        var dir = Path.GetDirectoryName(Exe)!;
        if (Environment.GetEnvironmentVariable("REVIEWLOOP_TEST_PACKAGE") != null)
            Assert.DoesNotContain(Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories),
                file => Path.GetExtension(file) is ".ps1" or ".psm1" or ".psd1" ||
                     Path.GetFileName(file).Contains("PowerShell", StringComparison.OrdinalIgnoreCase) ||
                     Path.GetFileName(file).Contains("System.Management.Automation", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("reviewloop", await f.Cli(0, "--help"));
        var skills = f.FileAt("test skills");
        for (int i = 0; i < 2; i++) await f.Cli(0, "install", "--skills-path", skills);
        var installed = Runs.Read(Path.Join(skills, "review-loop", "installation.json"));
        Assert.Equal(Runs.Canonical(Exe), Runs.Canonical(installed.Text("executablePath")));
        Assert.True(File.Exists(Path.Join(skills, "prompting", "SKILL.md")));
        await f.Cli(0, "install-agreements");
        Assert.True(File.Exists(f.FileAt("codex/AGENTS.md")));
        var missing = JsonNode.Parse(await f.Cli(2, "run", "--json"))!;
        Assert.Contains("--repo", missing.Text("Reason"));
        Assert.NotEmpty(missing.Array("NextSteps"));
        Assert.NotEmpty(JsonNode.Parse(await f.Cli(1, "status", "invalid")).Text("Error"));
        string[] run = ["run", "--repo", f.Repo, "--json", "--codex-path", Fake];
        await f.Cli(2, [.. run, "--requalification-dry-run"]);
        await f.Cli(2, [.. run, "--requalify-external-ref-change", " "]);
        var profiles = Path.Combine(f.Home, "profiles");
        Assert.False(Directory.Exists(profiles));
        Directory.CreateDirectory(profiles);
        var previous = f.FileAt("previous");
        Directory.CreateDirectory(Path.Combine(previous, "profiles"));
        f.Variables["REVIEWLOOP_LEGACY_ROOT"] = previous;
        var legacy = Path.Join(previous, "profiles", "review.psd1");
        var target = f.FileAt("migrated.toml");
        var data = $$"""
            @{
                Name = 'Package'
                RepositoryPath = '{{f.Repo.Replace("'", "''")}}/'
                LogRoot = '{{f.FileAt("logs").Replace("'", "''")}}'
                ReviewBase = '{{f.Head}}'
                CleanPassesRequired = 1
                MaxReviewCycles = 1
                AutoCommit = $false
                HostGates = @(@{Name='Patch';FilePath='git';Arguments=@('diff','--check')})
            }
            """;
        File.WriteAllText(legacy, data.Replace("$false", "'false'"));
        await f.Cli(1, "migrate", legacy, target);
        Assert.False(File.Exists(target));
        File.WriteAllText(legacy, data);
        await f.Cli(0, "migrate", legacy, target);
        var migrated = File.ReadAllText(target);
        await f.Cli(1, "migrate", legacy, target);
        Assert.Equal(data, File.ReadAllText(legacy));
        Assert.Equal(migrated, File.ReadAllText(target));
        Assert.Contains("--check", migrated);
        Assert.Contains("needs conversion", await f.Cli(2, run));
        Assert.Empty(Directory.GetFiles(profiles));
        File.Copy(target, Path.Join(profiles, "converted.toml"));
        var pid = f.FileAt("child.pid");
        f.Variables["CODEX_REVIEW_LOOP_FAKE_PROBE_CHILD"] = pid;
        f.Queue(Clean);
        var response = JsonNode.Parse(await f.Cli(0, run))!;
        Assert.Equal("completed", response.Text("Status"));
        Assert.Single(Directory.GetFiles(profiles, "*.toml"));
        Assert.Equal(new[] { "orientation", "", "completion" }, f.Calls.Select(c => c.Text("phase")));
        Assert.Equal(f.Head, f.Calls[1].Strings("arguments").Last());
        Assert.Equal(f.Head, f.Git("rev-parse", "HEAD"));
        Assert.Empty(f.Git("status", "--porcelain"));
        int child = int.Parse(File.ReadAllText(pid));
        try
        {
            using var process = Process.GetProcessById(child);
            if (OperatingSystem.IsLinux() && File.ReadAllText($"/proc/{child}/stat").Contains(") Z ")) return;
            if (!process.WaitForExit(2000))
            {
                process.Kill(true);
                Assert.Fail("Model probe left a live descendant.");
            }
        }
        catch (ArgumentException) { } // Already reaped.
    }
}
