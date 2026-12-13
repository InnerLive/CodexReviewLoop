using System.Text;
using Xunit;

namespace ReviewLoop.Tests;

public sealed class InstallationTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reviewloop-install-");
    const string Start = "<!-- codex-smallest-complete-work:start -->";
    const string End = "<!-- codex-smallest-complete-work:end -->";
    const string OldBlock = Start + "\nold text\n" + End;
    string Agents => Path.Combine(root.FullName, "AGENTS.md");
    string Skills => Path.Combine(root.FullName, "installed skills");
    string ReviewSkill => Path.Combine(Skills, "review-loop");
    static string Package => AppContext.BaseDirectory;
    static string Rules => File.ReadAllText(Path.Combine(Package, "docs", "smallest-complete-work.md"));

    public void Dispose()
    {
        if (OperatingSystem.IsWindows())
            foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
        root.Delete(true);
    }

    [Fact]
    public void BundledRulesAreOneEnglishBlock()
    {
        Assert.StartsWith(Start, Rules);
        Assert.EndsWith(End, Rules.TrimEnd());
        Assert.Contains("# Smallest Complete Work", Rules);
        Assert.DoesNotMatch("vollstaendig|massgeblich|Aenderung", Rules);
        Assert.Equal(Rules.TrimEnd(), Installation.WithAgreements(Rules, "").TrimEnd());
        Assert.Throws<InvalidDataException>(() => Installation.WithAgreements(Rules + Rules, ""));
    }

    [Theory]
    [InlineData("\r\n")]
    [InlineData("\n")]
    public void CreatePrependAndRefreshIdempotentlyPreservesUserGuidance(string newline)
    {
        void Install() => Installation.Agreements(Package, root.FullName, Assert.Fail);
        Install();
        Assert.Equal(Rules.TrimEnd(), File.ReadAllText(Agents).TrimEnd());
        var original = "# Existing guidance" + newline + "Preserve this rule without a trailing newline.";
        File.WriteAllText(Agents, original);
        Install();
        var first = File.ReadAllText(Agents);
        Assert.Equal(Rules.TrimEnd().ReplaceLineEndings(newline) + newline + newline + original, first);
        Install();
        Assert.Equal(first, File.ReadAllText(Agents));
    }

    [Fact]
    public void DuplicateManagedBlocksMoveToTheBeginning()
    {
        var current = $"# Before\n{OldBlock}\n# Between\n{OldBlock}\n# After";
        var text = Installation.WithAgreements(Rules, current);
        Assert.Equal(Rules.TrimEnd().ReplaceLineEndings("\n") + "\n\n# Before\n# Between\n# After", text);
    }

    [Theory]
    [InlineData(Start + "\nmissing end")]
    [InlineData(End)]
    [InlineData(Start + "\n" + OldBlock + "\n" + End)]
    [InlineData("non-marker text " + OldBlock)]
    public void InvalidMarkersDoNotChangeTheFile(string text)
    {
        File.WriteAllText(Agents, text, Encoding.UTF8);
        var original = File.ReadAllBytes(Agents);
        Assert.Throws<InvalidDataException>(() => Installation.Agreements(Package, root.FullName, Assert.Fail));
        Assert.Equal(original, File.ReadAllBytes(Agents));
    }

    [Fact]
    public void WarnsOnlyWhenAGlobalOverrideTakesPrecedence()
    {
        var path = Path.Combine(root.FullName, "AGENTS.override.md");
        File.WriteAllText(path, " \n");
        List<string> warnings = [];
        Installation.Agreements(Package, root.FullName, warnings.Add);
        Assert.Empty(warnings);
        File.WriteAllText(path, "User override");
        Installation.Agreements(Package, root.FullName, warnings.Add);
        Assert.Contains("takes precedence", Assert.Single(warnings));
        Assert.Equal("User override", File.ReadAllText(path));
        Assert.StartsWith(Start, File.ReadAllText(Agents));
    }

    string PreparePackage()
    {
        var path = Directory.CreateDirectory(Path.Combine(root.FullName, "installed package")).FullName;
        File.WriteAllText(Path.Combine(path, OperatingSystem.IsWindows() ? "reviewloop.exe" : "reviewloop"), "");
        foreach (var skill in new[] { "review-loop", "prompting" })
        {
            var directory = Directory.CreateDirectory(Path.Combine(path, "skills", skill));
            File.Copy(Path.Combine(Package, "skills", skill, "SKILL.md"), Path.Combine(directory.FullName, "SKILL.md"));
        }
        return path;
    }

    [Fact]
    public void InstallsBothBundledSkillsAndRefreshesOnlyManagedFiles()
    {
        var package = PreparePackage();
        Installation.Skills(package, Skills);
        var binding = Runs.Read(Path.Combine(ReviewSkill, "installation.json"));
        Assert.Equal(package, binding["repositoryPath"]!.ToString());
        Assert.Equal(Path.Combine(package, OperatingSystem.IsWindows() ? "reviewloop.exe" : "reviewloop"),
            binding["executablePath"]!.ToString());
        var guidance = File.ReadAllText(Path.Combine(ReviewSkill, "SKILL.md"));
        foreach (var text in new[] { "AfterRole", "AfterRound", "BeforeCommit", "BeforeCompletion",
            "reassess", "critic", "release", "status", "--since", "installation.json", "executablePath",
            "--reviewer-instructions", "--task-context", "--model-tier", "prompting", "reload" })
            Assert.Contains(text, guidance, StringComparison.OrdinalIgnoreCase);
        var note = Path.Combine(ReviewSkill, "personal-note.md");
        File.WriteAllText(note, "Keep my note.");
        File.WriteAllText(Path.Combine(ReviewSkill, "SKILL.md"), "stale");
        Installation.Skills(package, Skills);
        Assert.Equal("Keep my note.", File.ReadAllText(note));
        foreach (var skill in new[] { "review-loop", "prompting" })
            Assert.Equal(File.ReadAllBytes(Path.Combine(Package, "skills", skill, "SKILL.md")),
                File.ReadAllBytes(Path.Combine(Skills, skill, "SKILL.md")));
    }

    [Fact]
    public void MissingPackageFilesDoNotPartiallyUpdateASkill()
    {
        var package = PreparePackage();
        var manifest = Path.Combine(package, "skills", "review-loop", "SKILL.md");
        File.Delete(manifest);
        Assert.Throws<FileNotFoundException>(() => Installation.Skills(package, Skills));
        Assert.False(Directory.Exists(Skills));
    }

    [Fact]
    public void LinkedWorktreeCannotShadowPackageBindingOrManifests()
    {
        var package = PreparePackage();
        var linked = Path.Combine(root.FullName, "linked");
        var git = new GitClient("git", _ => { });
        void Git(params string[] args)
        {
            var result = git.Run(["-C", package, "-c", "user.name=Test", "-c", "user.email=test@example.com",
                "-c", "commit.gpgSign=false", "-c", "core.hooksPath=" + Path.Combine(root.FullName, "no-hooks"), .. args]);
            Assert.True(result.ExitCode == 0, result.Stderr);
        }
        Git("init", "-q", "-b", "main");
        Git("add", "skills");
        Git("commit", "-qm", "installer fixture");
        Git("worktree", "add", "-q", "--detach", linked, "HEAD");
        var current = Environment.CurrentDirectory;
        try
        {
            Environment.CurrentDirectory = linked;
            File.WriteAllText(Path.Combine(linked, "skills", "review-loop", "SKILL.md"), "unpublished worktree skill");
            Installation.Skills(package, Skills);
            Assert.Equal(package, Runs.Read(Path.Combine(ReviewSkill, "installation.json"))["repositoryPath"]!.ToString());
            Assert.Equal(File.ReadAllText(Path.Combine(package, "skills", "review-loop", "SKILL.md")),
                File.ReadAllText(Path.Combine(ReviewSkill, "SKILL.md")));
        }
        finally
        {
            Environment.CurrentDirectory = current;
            Git("worktree", "remove", "--force", linked);
        }
        Assert.False(Directory.Exists(linked));
    }
}
