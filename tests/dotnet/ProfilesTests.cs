using System.Collections;
using Xunit;

namespace ReviewLoop.Tests;

public sealed class ProfilesTests : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reviewloop-profile-");
    string Profile => Path.Combine(root.FullName, "project.toml");
    string Legacy => Path.Combine(root.FullName, "legacy.psd1");
    const string Minimal = "Name='Sample'\nReviewBase='Auto'\nLogRoot='logs'\n";
    Configuration Load(string settings = "", string gates = "[]")
    {
        File.WriteAllText(Profile, Minimal + "HostGates=" + gates + "\n" + settings);
        return Configuration.Load(Profile);
    }

    string NewRepo(string parent)
    {
        var path = Directory.CreateDirectory(Path.Combine(root.FullName, parent, "My Repo")).FullName;
        var git = new GitClient("git", _ => { });
        var result = git.Run(["-C", path, "init", "-q", "-b", "main"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        return Profiles.Root(path);
    }

    public void Dispose() => Fixture.DeleteTemporaryRoot(root);

    [Fact]
    public void PackageHasNoRepositorySpecificProfiles()
    {
        var profiles = Path.Combine(AppContext.BaseDirectory, "profiles");
        if (Directory.Exists(profiles))
            Assert.DoesNotContain(Directory.GetFiles(profiles), p => Path.GetExtension(p) is ".psd1" or ".toml");
    }

    [Fact]
    public void ModelSelectionPrefersExplicitEvenAutoThenProfileThenEnvironment()
    {
        const string variable = "CODEX_REVIEW_LOOP_MODEL_TIER";
        var previous = Environment.GetEnvironmentVariable(variable);
        try
        {
            Environment.SetEnvironmentVariable(variable, "Quality");
            Assert.Equal(("Quality", variable), Load().SelectTier(null));
            var profile = Load("ModelTier='balanced'");
            Assert.Equal(("Balanced", "profile"), profile.SelectTier(null));
            Assert.Equal(("Auto", "command line"), profile.SelectTier("auto"));
            Assert.Throws<InvalidDataException>(() => profile.SelectTier("unrecognized"));
        }
        finally { Environment.SetEnvironmentVariable(variable, previous); }
    }

    [Theory]
    [InlineData("Economy", "gpt-6.2-sol/high gpt-6.2-sol/medium gpt-6.1-sol/medium gpt-6-luna/medium gpt-6.2-sol/medium gpt-6-luna/low")]
    [InlineData("Balanced", "gpt-6.2-sol/high gpt-6.2-sol/high gpt-6.1-sol/high gpt-6.2-sol/medium gpt-6.2-sol/medium gpt-6-luna/low")]
    [InlineData("Quality", "gpt-6.2-astra/high gpt-6.2-astra/high gpt-6.1-sol/high gpt-6.2-sol/medium gpt-6.2-sol/medium gpt-6-luna/low")]
    public void FormerShippedPairsInheritEveryTierAndSupplyMissingRoles(string tier, string expected)
    {
        var config = Load("""
            [Roles]
            Reviewer={Model='gpt-5.6-sol',Thinking='high'}
            Architect={Model='gpt-5.6-sol',Thinking='max'}
            PointFixer={Model='gpt-5.6-sol',Thinking='high'}
            FindingVerifier={Model='retired',Thinking='old'}
            """);
        var settings = new ModelSettings(tier, "profile", Configuration.Presets(tier));
        string[] names = ["Reviewer", "Architect", "Fixer", "Critic", "LessonsLearned", "ReviewClassifier"];
        Assert.Equal(expected, string.Join(" ", names.Select(name =>
        {
            var pair = config.Role(name, settings);
            return $"{pair.Model}/{pair.Thinking}";
        })));
        Load("""
            Roles.Critic={Model='gpt-5.6-sol',Thinking='xhigh'}
            Roles.Fixer={Model='custom',Thinking='medium'}
            Roles.ReviewClassifier={Model='gpt-5.6-luna',Thinking='low'}
            RoleOverrides.Fixer={Model='gpt-5.6-sol',Thinking='high'}
            """);
        config.Reload();
        Assert.Equal(new RoleModel("gpt-5.6-sol", "xhigh"), config.Role("Critic", settings));
        Assert.Equal(new RoleModel("gpt-5.6-sol", "high"), config.Role("Fixer", settings));
        Assert.Equal(new RoleModel("gpt-6-luna", "low"), config.Role("ReviewClassifier", settings));
    }

    [Theory]
    [InlineData("prolite", "Balanced")]
    [InlineData("Pro", "Balanced")]
    [InlineData("promax", "Balanced")]
    [InlineData("plus", "Economy")]
    [InlineData("business", "Economy")]
    [InlineData("team", "Economy")]
    [InlineData("other", "Economy")]
    [InlineData("", "Economy")]
    public void AutoUsesPlanAndPreflightRequiresAllEffectivePairs(string plan, string expected)
    {
        var config = Load();
        Dictionary<string, string[]> catalog = new()
        {
            ["gpt-6.2-sol"] = ["medium", "high"],
            ["gpt-6.1-sol"] = ["medium", "high"],
            ["gpt-6-luna"] = ["low", "medium"]
        };
        var selection = config.SelectTier("Auto");
        var settings = config.InitializeModels(selection, plan, catalog);
        Assert.Equal(expected, settings.Tier);
        if (plan is "" or "other") Assert.Contains("no recognized", settings.Source);
        config.RequireCompatibleTier(null, settings);
        config.RequireCompatibleTier("Auto", settings);
        config.RequireCompatibleTier(expected, settings);
        Assert.Throws<InvalidDataException>(() => config.RequireCompatibleTier("Quality", settings));
        var error = Assert.Throws<InvalidDataException>(() => config.InitializeModels(config.SelectTier("Quality"), plan, catalog));
        Assert.Contains("Reviewer (gpt-6.2-astra/high)", error.Message);
        Assert.Contains("Architect (gpt-6.2-astra/high)", error.Message);
        Load("RoleOverrides.Fixer={Model='custom',Thinking='high'}");
        config.Reload();
        catalog["custom"] = ["medium"];
        error = Assert.Throws<InvalidDataException>(() => config.InitializeModels(selection, plan, catalog));
        Assert.Contains("Fixer (custom/high)", error.Message);
        catalog["custom"] = ["high"];
        Assert.Equal(expected, config.InitializeModels(selection, plan, catalog).Tier);
    }

    [Fact]
    public void ExistingProfilesInheritDefaultsWithoutRewriting()
    {
        var config = Load();
        Assert.Equal(2, config.CleanPassesRequired);
        Assert.Equal(12, config.MaxReviewCycles);
        Assert.Equal(2, config.MaxFixAttempts);
        Assert.Equal("", config.ReviewerInstructions);
        Assert.Equal(5, config.CriticStartAfterReviews);
        Assert.Equal(6, config.LessonsLearnedCommitThreshold);
        Assert.False(config.ReviewAfterLessonsLearnedCommit);
        Assert.True(config.AutoCommit);
        Assert.Equal("Review-Loop", config.CommitMessagePrefix);
        Assert.Equal(30, config.InactivityTimeoutMinutes);
        Assert.Equal(1800, config.InactivityTimeoutSeconds);
        Assert.Equal("Fail", config.TargetedTestRepositoryChanges.Mode);
        Assert.Equal(Path.Combine(root.FullName, "logs", "reviewloop-vNext"), config.LogRoot);
        Assert.Equal(Minimal + "HostGates=[]\n", File.ReadAllText(Profile));
    }

    [Fact]
    public void ProfileOwnerCanExceedRecommendationsOrDisableInactivity()
    {
        var config = Load("""
            CleanPassesRequired=7
            MaxReviewCycles=1
            MaxFixAttempts=9
            InactivityTimeoutMinutes=-5
            AutoCommit=false
            """);
        Assert.Equal(7, config.CleanPassesRequired);
        Assert.Equal(1, config.MaxReviewCycles);
        Assert.Equal(9, config.MaxFixAttempts);
        Assert.Equal(-5, config.InactivityTimeoutMinutes);
        Assert.Equal(0, config.InactivityTimeoutSeconds);
        Assert.False(config.AutoCommit);
        Assert.Equal(int.MaxValue * 60L, Load("InactivityTimeoutMinutes=2147483647").InactivityTimeoutSeconds);
    }

    [Theory]
    [InlineData("CriticInterval=0", 0)]
    [InlineData("CriticInterval=2", 5)]
    [InlineData("CriticInterval=0\nCriticStartAfterReviews=9", 9)]
    [InlineData("CriticInterval=5\nCriticStartAfterReviews=0", 0)]
    [InlineData("CriticStartAfterReviews=2147483647", int.MaxValue)]
    public void LegacyCriticMigrationHonorsExplicitThresholdAndDoesNotChangeIdentity(string input, int expected)
    {
        string fingerprint = Load().Fingerprint("base", null, "");
        var config = Load(input);
        Assert.Equal(expected, config.CriticStartAfterReviews);
        Assert.Equal(fingerprint, config.Fingerprint("base", null, ""));
        Assert.EndsWith(input, File.ReadAllText(Profile));
    }

    [Theory]
    [InlineData("CriticStartAfterReviews=-1")]
    [InlineData("CriticStartAfterReviews=2147483648")]
    [InlineData("CriticStartAfterReviews='5'")]
    [InlineData("CriticStartAfterReviews=true")]
    [InlineData("CriticStartAfterReviews=3.5")]
    [InlineData("CriticInterval=-1\nCriticStartAfterReviews=1")]
    [InlineData("CriticInterval='invalid'")]
    [InlineData("ModelTier='fast'")]
    [InlineData("AutoCommit='false'")]
    [InlineData("ReviewAfterLessonsLearnedCommit=0")]
    [InlineData("RepositoryPath='../other'")]
    [InlineData("UnknownSetting=true")]
    [InlineData("RoleOverrides.Verifier={Model='x',Thinking='high'}")]
    [InlineData("RoleOverrides.Architect={Model='x'}")]
    [InlineData("Roles.Reviewer={Model='',Thinking='medium'}")]
    [InlineData("Roles.Fixer={Model='x',Thinking='unsupported'}")]
    [InlineData("TargetedTestRepositoryChanges={Mode='RestoreMatching',PathRegex=['safe']}")]
    [InlineData("TargetedTestRepositoryChanges={Mode='RestoreAll',PathRegex=[]}")]
    [InlineData("TargetedTestRepositoryChanges={Mode='Fail',Unknown=true}")]
    [InlineData("TargetedTestRepositoryChanges={Mode='Ignore'}")]
    [InlineData("TargetedTestRepositoryChanges='Fail'")]
    public void RejectsUnsupportedSettings(string input) =>
        Assert.Throws<InvalidDataException>(() => Load(input));

    const string Gate = "Name='Test',FilePath='tool',Arguments=['test','file path']";

    [Fact]
    public void RepositoryChangesAreExplicitAndHostPatternsUsePlatformCase()
    {
        var config = Load("TargetedTestRepositoryChanges={Mode='RestoreAll'}",
            "[{" + Gate + "},{" + Gate + ",RepositoryChanges={Mode='RestoreMatching',PathRegex=['^out/','[.]log$']}}]");
        Assert.True(config.TargetedTestRepositoryChanges.Allows("any/file"));
        Assert.False(config.HostGates[0].RepositoryChanges.Allows("out/file"));
        var policy = config.HostGates[1].RepositoryChanges;
        Assert.False(policy.Allows("src/file"));
        Assert.True(policy.Allows(Path.Combine("out", "file")));
        Assert.True(policy.Allows("trace.log"));
        Assert.Equal(OperatingSystem.IsWindows(), policy.Allows("OUT/file"));
        Assert.Equal(["test", "file path"], config.HostGates[1].Arguments);
    }

    [Theory]
    [InlineData("'Fail'")]
    [InlineData("{}")]
    [InlineData("{Mode='Ignore'}")]
    [InlineData("{Mode='RestoreAll',Other=true}")]
    [InlineData("{Mode='Fail',PathRegex=['foo']}")]
    [InlineData("{Mode='RestoreMatching'}")]
    [InlineData("{Mode='RestoreMatching',PathRegex=[]}")]
    [InlineData("{Mode='RestoreMatching',PathRegex=[' ']}")]
    [InlineData("{Mode='RestoreMatching',PathRegex='out'}")]
    [InlineData("{Mode='RestoreMatching',PathRegex=[123]}")]
    [InlineData("{Mode='RestoreMatching',PathRegex=['[']}")]
    public void InvalidHostPoliciesFailBeforeExecution(string policy)
    {
        var error = Record.Exception(() => Load("", "[{" + Gate + ",RepositoryChanges=" + policy + "}]"));
        Assert.True(error is InvalidDataException or System.Text.RegularExpressions.RegexParseException, error?.ToString());
    }

    [Fact]
    public void ReloadPublishesValidatedSettingsAndReadableChangesAsOneSnapshot()
    {
        const string oldGate = "[{Name='fake gate',FilePath='pwsh',Arguments=['-NoProfile','-Command','exit 0']}]";
        const string newGate = "[{Name='Solution tests',FilePath='dotnet',Arguments=['test','./Sample.sln']}]";
        var config = Load("MaxReviewCycles=6\nRoles.Fixer={Model='fake',Thinking='high'}", oldGate);
        string fingerprint = config.Fingerprint("base", null, "");
        Load("""
            MaxReviewCycles=7
            AutoCommit=false
            CommitMessagePrefix="private-prefix-value"
            Roles.Fixer={Model='fake',Thinking='xhigh'}
            """, newGate);
        List<string> messages = [];
        config.Reload(messages.Add);
        Assert.Equal(7, config.MaxReviewCycles);
        Assert.False(config.AutoCommit);
        Assert.Equal("private-prefix-value", config.CommitMessagePrefix);
        Assert.Equal("dotnet", Assert.Single(config.HostGates).FilePath);
        Assert.Equal(fingerprint, config.Fingerprint("base", null, ""));
        Assert.Contains("Reloaded live profile settings", messages);
        Assert.Contains("MaxReviewCycles: 6 -> 7", messages);
        Assert.Contains("AutoCommit: enabled -> disabled", messages);
        Assert.Contains("CommitMessagePrefix updated", messages);
        Assert.Contains("HostGates:", messages);
        Assert.Contains("Before:", messages);
        Assert.Contains("fake gate: pwsh -NoProfile -Command 'exit 0'", messages);
        Assert.Contains("After:", messages);
        Assert.Contains("Solution tests: dotnet test ./Sample.sln", messages);
        Assert.Contains("Fixer: fake/high -> fake/xhigh", messages);
        Assert.DoesNotContain(messages, m => m.Contains("private-prefix-value") || m.Contains("[{") || m.Contains("\"Arguments\""));

        messages.Clear();
        config.Reload(messages.Add);
        File.WriteAllText(Profile, Minimal + "MaxReviewCycles=99\nHostGates=[{}]");
        Assert.Throws<InvalidDataException>(() => config.Reload(messages.Add));
        Assert.Equal(7, config.MaxReviewCycles);
        Assert.Equal("dotnet", Assert.Single(config.HostGates).FilePath);
        Assert.Empty(messages);
    }

    [Fact]
    public void FingerprintSeparatesReviewInputsFromLiveSettings()
    {
        var config = Load("ReviewerInstructions='A'");
        var inherited = config.Fingerprint("base", null, "task");
        var explicitInstructions = config.Fingerprint("base", "override", "task");
        var changed = Load("ReviewerInstructions='B'");
        config.Reload();
        Assert.Equal("A", config.ReviewerInstructions);
        Assert.Equal(inherited, config.Fingerprint("base", null, "task"));
        Assert.NotEqual(inherited, changed.Fingerprint("base", null, "task"));
        Assert.Equal(explicitInstructions, changed.Fingerprint("base", "override", "task"));
        Assert.NotEqual(explicitInstructions, config.Fingerprint("other", "override", "task"));
        Assert.NotEqual(explicitInstructions, config.Fingerprint("base", "override", "other"));
        var live = Load("""
            ReviewerInstructions='A'
            CleanPassesRequired=5
            MaxReviewCycles=24
            LessonsLearnedCommitThreshold=9
            ReviewAfterLessonsLearnedCommit=true
            MaxFixAttempts=7
            TargetedTestRepositoryChanges={Mode='RestoreAll'}
            AutoCommit=false
            CommitMessagePrefix='Reloaded'
            """);
        Assert.Equal(inherited, live.Fingerprint("base", null, "task"));
    }

    [Fact]
    public void DiscoveryReusesCanonicalBindingAndNumbersRepositoriesIndependently()
    {
        var a = NewRepo("first");
        var b = NewRepo("second");
        var nested = Directory.CreateDirectory(Path.Combine(a, "subdirectory")).FullName;
        Assert.Equal(a, Profiles.Root(nested));
        Assert.Throws<FileNotFoundException>(() => Profiles.Resolve(a, null, true, root.FullName));
        var first = Profiles.Resolve(a, null, false, root.FullName);
        var second = Profiles.Resolve(b, null, false, root.FullName);
        Assert.Equal("My-Repo-001.toml", Path.GetFileName(first));
        Assert.Equal("My-Repo-002.toml", Path.GetFileName(second));
        Assert.Equal(first, Profiles.Resolve(a, null, true, root.FullName));
        Assert.True(Profiles.MatchesRepository(nested, a));
        Assert.Throws<InvalidDataException>(() => Configuration.Load(first, b));
        var data = Profiles.Read(first);
        Assert.Equal(a, data["RepositoryPath"]);
        Assert.Equal("My Repo", data["Name"]);
        Assert.False(data.ContainsKey("Roles"));
        Assert.False(data.ContainsKey("ModelTier"));
        Assert.Empty(Assert.IsType<Hashtable>(data["RoleOverrides"]));
        var config = Configuration.Load(first, a);
        Assert.Equal("Auto", config.ReviewBase);
        Assert.Equal(Path.Combine(root.FullName, "runs", "reviewloop-vNext"), config.LogRoot);
        Assert.Equal(["diff", "--check"], Assert.Single(config.HostGates).Arguments);
        foreach (var phrase in new[] { "Optional model tier", "Host gates", "RestoreMatching", "RestoreAll",
            "2-3 clean passes", "6-30 review cycles", "2-5 fixer calls" })
            Assert.Contains(phrase, File.ReadAllText(first));
        File.Copy(first, Path.Combine(root.FullName, "profiles", "duplicate.toml"));
        Assert.Throws<InvalidDataException>(() => Profiles.Resolve(a, null, false, root.FullName));
        Assert.Equal(first, Profiles.Resolve(a, first, false, root.FullName));
    }

    [Fact]
    public void CreatesExplicitProfileAndOnlyInfersAnUnambiguousSolution()
    {
        var repo = NewRepo("repo");
        Assert.Throws<FileNotFoundException>(() => Profiles.Resolve(repo, Profile, true, root.FullName));
        File.WriteAllText(Path.Combine(repo, "-Sample.slnx"), "");
        Assert.Equal(Profile, Profiles.Resolve(repo, Profile, false, root.FullName));
        var config = Configuration.Load(Profile);
        Assert.Equal("dotnet", config.HostGates[0].FilePath);
        Assert.Equal(["test", "./-Sample.slnx"], config.HostGates[0].Arguments);
        File.WriteAllText(Path.Combine(repo, "other.sln"), "");
        var other = Profiles.Resolve(repo, null, false, root.FullName);
        Assert.Equal("git", Assert.Single(Configuration.Load(other).HostGates).FilePath);
    }

    [Fact]
    public void DiscoveryNeverSilentlyBypassesLocalOrInstalledLegacyPolicy()
    {
        var repo = NewRepo("repo");
        var old = Directory.CreateDirectory(Path.Combine(root.FullName, "profiles"));
        var legacy = Path.Combine(old.FullName, "legacy.psd1");
        File.WriteAllText(legacy, "@{RepositoryPath='" + repo.Replace("'", "''") + "'}");
        Assert.Throws<InvalidDataException>(() => Profiles.Resolve(repo, null, false, root.FullName));
        Assert.Empty(old.GetFiles("*.toml"));
        var codex = Directory.CreateDirectory(Path.Combine(repo, ".codex"));
        var local = Path.Combine(codex.FullName, "review-loop.toml");
        File.WriteAllText(local, Minimal + "HostGates=[]");
        Assert.Equal(local, Profiles.Resolve(repo, null, false, root.FullName));
        var preferred = Path.Combine(repo, ".codex-review-loop");
        File.Copy(legacy, preferred + ".psd1");
        Assert.Throws<InvalidDataException>(() => Profiles.Resolve(repo, null, false, root.FullName));
        File.Copy(local, preferred + ".toml");
        Assert.Equal(preferred + ".toml", Profiles.Resolve(repo, null, false, root.FullName));
    }

    [Fact]
    public void ConversionPreservesTypedValuesUnicodeCommentsLiteralTextAndOriginalLocation()
    {
        var source = Path.Combine(Directory.CreateDirectory(Path.Combine(root.FullName, "profiles")).FullName, "old.psd1");
        const string text = """
            <# Old generated profile #>
            @{
                Name = 'Sämple''s project'; ReviewBase = "Auto"
                ReviewerInstructions = @'
            first line
            $a [literal] "quote" 😃
            '@
                LogRoot = '.\runs' # relative to the original installation
                AutoCommit = $false
                MaxReviewCycles = 17
                HostGates = @(
                    @{ Name = 'check'; FilePath = 'git'; Arguments = 'diff', '--check' }
                    @{ Name = "tests"; FilePath = 'dotnet'; Arguments = @('test', 'paths with spaces')
                       RepositoryChanges = @{ Mode = "RestoreMatching"; PathRegex = @('^out/') } }
                )
                Roles = @{PointFixer = @{Model = "custom"; Thinking = "high"}; Verifier = @{}}
            }
            """;
        File.WriteAllText(source, text);
        Profiles.Import(source, Profile);
        var config = Configuration.Load(Profile);
        Assert.Equal("Sämple's project", config.Name);
        Assert.Equal("first line\n$a [literal] \"quote\" 😃", config.ReviewerInstructions.ReplaceLineEndings("\n"));
        Assert.False(config.AutoCommit);
        Assert.Equal(17, config.MaxReviewCycles);
        Assert.Equal(Path.Combine(root.FullName, "runs", "reviewloop-vNext"), config.LogRoot);
        Assert.Equal(["diff", "--check"], config.HostGates[0].Arguments);
        Assert.Equal("paths with spaces", config.HostGates[1].Arguments[1]);
        Assert.True(config.HostGates[1].RepositoryChanges.Allows("out/test"));
        Assert.Equal("custom", config.Role("Fixer", new("Balanced", "profile", Configuration.Presets("Balanced"))).Model);
        Assert.Equal(text, File.ReadAllText(source));
        var before = File.ReadAllBytes(Profile);
        Assert.Throws<IOException>(() => Profiles.Import(source, Profile));
        Assert.Equal(before, File.ReadAllBytes(Profile));
    }

    [Fact]
    public void DetachedRelativeLogRootRequiresTheOriginalInstallationPath()
    {
        File.WriteAllText(Legacy, "@{Name='repo';LogRoot='logs';ReviewBase='Auto';HostGates=@()}");
        Assert.Throws<InvalidDataException>(() => Profiles.Import(Legacy, Profile));
        Profiles.Import(Legacy, Profile, root.FullName);
        Assert.Equal(Path.Combine(root.FullName, "logs", "reviewloop-vNext"), Configuration.Load(Profile).LogRoot);
    }

    [Theory]
    [InlineData("@{Name=$(Get-Date)}")]
    [InlineData("@{Name=\"$env:PATH\"}")]
    [InlineData("@{Name=Invoke-Expression}")]
    [InlineData("@{Name='one';NAME='two'}")]
    [InlineData("@{Name='unterminated}")]
    [InlineData("@{Name='x'}; Write-Host 'command'")]
    [InlineData("@{Name='x';ReviewBase='Auto';LogRoot='logs';HostGates=@(@{})}")]
    [InlineData("@{Name='x';ReviewBase='Auto';LogRoot='';HostGates=@()}")]
    public void RejectsDynamicOrInvalidProfilesWithoutInstallingAnything(string text)
    {
        File.WriteAllText(Legacy, text);
        Assert.Throws<InvalidDataException>(() => Profiles.Import(Legacy, Profile, root.FullName));
        Assert.Equal(text, File.ReadAllText(Legacy));
        Assert.Equal(Legacy, Assert.Single(Directory.GetFiles(root.FullName)));
    }
}
