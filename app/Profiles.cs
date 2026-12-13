using System.Collections;
using System.Text.RegularExpressions;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tomlyn;
using Tomlyn.Model;

namespace ReviewLoop;

internal static class Profiles
{
    // Keep case-insensitive lookup in one place. TOML itself allows keys which
    // differ only by case. Silently overwriting one would be unsafe for gates.
    static object ConvertValue(object? value)
    {
        if (value is TomlTable table)
        {
            var result = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, item) in table) result.Add(key, ConvertValue(item));
            return result;
        }
        return value switch
        {
            bool or string or long or int => value,
            IEnumerable list => list.Cast<object>().Select(ConvertValue).ToArray(),
            _ => throw new InvalidDataException("Unsupported or null profile value.")
        };
    }

    public static Hashtable Read(string path)
    {
        if (!path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Expected a TOML profile.");
        return Parse(File.ReadAllText(path, new System.Text.UTF8Encoding(false, true)));
    }

    static Hashtable Parse(string text)
    {
        var result = (Hashtable)ConvertValue(TomlSerializer.Deserialize<TomlTable>(text));
        foreach (string key in result.Keys)
            if (!Known.Contains(key, StringComparer.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsupported profile key '{key}'.");
        return result;
    }

    static readonly string[] Known = [
        "Name", "RepositoryPath", "ReviewBase", "ReviewerInstructions", "LogRoot", "CleanPassesRequired",
        "MaxReviewCycles", "CriticStartAfterReviews", "CriticInterval", "LessonsLearnedCommitThreshold",
        "ReviewAfterLessonsLearnedCommit", "MaxFixAttempts", "InactivityTimeoutMinutes",
        "TargetedTestRepositoryChanges", "AutoCommit", "CommitMessagePrefix", "HostGates",
        "ModelTier", "Roles", "RoleOverrides"
    ];

    // Let Tomlyn quote strings and encode Unicode scalars. JSON surrogate-pair
    // escapes would produce invalid TOML for characters beyond the BMP.
    static object ForToml(object value)
    {
        if (value is Hashtable map)
        {
            var table = new TomlTable();
            foreach (var key in map.Keys.Cast<string>().Order(StringComparer.Ordinal))
                table.Add(key, ForToml(map[key]!));
            return table;
        }
        if (value is object[] list)
        {
            var array = new TomlArray();
            foreach (var item in list) array.Add(ForToml(item));
            return array;
        }
        return value is int n ? (long)n : value;
    }

    static void WriteNew(string path, Hashtable values)
    {
        path = Path.GetFullPath(path);
        if (!path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Profile destination must end in .toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string[] lines = [
                "# ReviewLoop project profile. ReviewBase is pinned on first use.",
                "# Optional model tier for new runs: Auto, Economy, Balanced or Quality.",
                "# Recommended: 2-3 clean passes on unchanged HEAD and 6-30 review cycles per invocation.",
                "# Recommended: 2-5 fixer calls before re-reviewing the retained candidate.",
                "# InactivityTimeoutMinutes limits silence. Set to 0 to disable.",
                "# Host gates run before commit. File mutations fail by default.",
                "# RestoreMatching needs PathRegex. RestoreAll assumes exclusive repository use.",
                TomlSerializer.Serialize((TomlTable)ForToml(values))
            ];
            File.WriteAllLines(temporary, lines);
            var parsed = Parse(File.ReadAllText(temporary));
            if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(values), JsonSerializer.SerializeToNode(parsed)))
                throw new InvalidDataException("Import changed a value. No profile has been installed.");
            _ = new Configuration(path, parsed, null);
            File.Move(temporary, path, false);
        }
        finally { File.Delete(temporary); }
    }

    internal static void Import(string source, string destination, string? originalRoot = null)
    {
        if (!source.EndsWith(".psd1", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a .psd1 input.");
        var values = LegacyProfile.Read(source);
        if (values["LogRoot"] is string log && !string.IsNullOrWhiteSpace(log) &&
            !Path.IsPathRooted(Environment.ExpandEnvironmentVariables(log)))
        {
            var directory = Directory.GetParent(Path.GetFullPath(source))!;
            if (originalRoot != null) directory = new DirectoryInfo(originalRoot);
            else if (directory.Name.Equals("profiles", StringComparison.OrdinalIgnoreCase))
                directory = directory.Parent!;
            else if (!File.Exists(Path.Combine(directory.FullName, "CodexReviewLoop.psm1")))
                throw new InvalidDataException("Relative LogRoot needs the original tool directory. Pass --from-root PATH.");
            if (!OperatingSystem.IsWindows()) log = log.Replace('\\', '/');
            values["LogRoot"] = Path.GetFullPath(Environment.ExpandEnvironmentVariables(log), directory.FullName);
        }
        WriteNew(destination, values);
    }

    // Installation-local profiles can live outside the reviewed repository.
    // Never replace a known binding with an automatically generated policy.
    internal static string? LegacyRoot()
    {
        var root = Environment.GetEnvironmentVariable("REVIEWLOOP_LEGACY_ROOT");
        if (!string.IsNullOrEmpty(root)) return Path.GetFullPath(root);
        var remembered = Path.Combine(Runs.Home, "legacy-root.txt");
        if (File.Exists(remembered)) return File.ReadAllText(remembered).Trim();
        if (Environment.GetEnvironmentVariable("REVIEWLOOP_HOME") != null) return null;
        var binding = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            ".agents", "skills", "review-loop", "installation.json");
        if (!File.Exists(binding)) return null;
        var installed = Runs.Read(binding);
        return installed["executablePath"] == null ? installed["repositoryPath"]?.ToString() : null;
    }

    internal static string Root(string path) => new Repository(Path.GetFullPath(Environment.ExpandEnvironmentVariables(path))).Root;

    internal static bool MatchesRepository(string configured, string repo)
    {
        var expanded = Environment.ExpandEnvironmentVariables(configured);
        return Path.IsPathFullyQualified(expanded) && Directory.Exists(expanded) && Runs.Same(Root(expanded), repo);
    }

    static void CheckLegacyProfiles(string repo, string home)
    {
        foreach (var root in new[] { Runs.Same(home, Runs.Home) ? LegacyRoot() : null, AppContext.BaseDirectory, home }.Distinct())
        {
            if (string.IsNullOrEmpty(root)) continue;
            var old = Path.Combine(root, "profiles");
            if (!Directory.Exists(old)) continue;
            foreach (var file in Directory.EnumerateFiles(old, "*.psd1"))
            {
                if (LegacyProfile.Read(file)["RepositoryPath"] is string path && MatchesRepository(path, repo))
                    throw new InvalidDataException($"Existing project profile {file} needs conversion. Use reviewloop migrate before starting.");
            }
        }
    }

    static string? FindProfile(string directory, string repo)
    {
        string? match = null;
        foreach (string file in Directory.EnumerateFiles(directory, "*.toml"))
        {
            if (Read(file)["RepositoryPath"] is not string path || !MatchesRepository(path, repo)) continue;
            if (match != null)
                throw new InvalidDataException($"Multiple profiles belong to '{repo}'. Choose one with --config.");
            match = file;
        }
        return match;
    }

    static string NextProfile(string directory, string name)
    {
        var stem = Regex.Replace(name, "[^A-Za-z0-9._-]+", "-").Trim('-', '.', '_');
        if (stem.Length == 0) stem = "repository";
        var pattern = new Regex("^" + Regex.Escape(stem) + @"-(\d+)$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        Directory.CreateDirectory(directory);
        long next = 1;
        foreach (var file in Directory.EnumerateFiles(directory, "*.toml"))
        {
            var match = pattern.Match(Path.GetFileNameWithoutExtension(file));
            if (match.Success) next = Math.Max(next, checked(long.Parse(match.Groups[1].Value) + 1));
        }
        return Path.Combine(directory, $"{stem}-{next:D3}.toml");
    }

    internal static string Resolve(string repo, string? requested, bool existingOnly, string? home = null)
    {
        home ??= Runs.Home;
        string profiles = Path.Combine(home, "profiles");
        if (requested is null)
        {
            foreach (string stem in new[] { ".codex-review-loop", Path.Combine(".codex", "review-loop") })
            {
                string local = Path.Combine(repo, stem);
                if (File.Exists(local + ".toml")) return local + ".toml";
                if (File.Exists(local + ".psd1")) throw new InvalidDataException($"Migrate {local}.psd1 before starting.");
            }
            if (Directory.Exists(profiles) && FindProfile(profiles, repo) is { } match) return match;
            CheckLegacyProfiles(repo, home);
            if (existingOnly) throw new FileNotFoundException("Missing profile for recovery.");
            requested = NextProfile(profiles, new DirectoryInfo(repo).Name);
        }
        string path = Path.GetFullPath(requested);
        if (!path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a .toml profile. Convert older files with migrate.");
        if (File.Exists(path)) return path;
        if (existingOnly) throw new FileNotFoundException("Missing profile for recovery.");
        var solutions = Directory.EnumerateFiles(repo).Where(p => Path.GetExtension(p).ToLowerInvariant() is ".sln" or ".slnx").ToList();
        List<object> gates = [];
        if (solutions.Count == 1) gates.Add(new Hashtable
        {
            ["Name"] = "Solution tests",
            ["FilePath"] = "dotnet",
            ["Arguments"] = new[] { "test", "./" + Path.GetFileName(solutions[0]) }
        });
        gates.Add(new Hashtable { ["Name"] = "Git diff check", ["FilePath"] = "git", ["Arguments"] = new[] { "diff", "--check" } });
        WriteNew(path, new Hashtable
        {
            ["Name"] = new DirectoryInfo(repo).Name,
            ["RepositoryPath"] = repo,
            ["ReviewBase"] = "Auto",
            ["LogRoot"] = Path.Combine(home, "runs"),
            ["HostGates"] = gates.ToArray(),
            ["ReviewerInstructions"] = "",
            ["CleanPassesRequired"] = 2,
            ["MaxReviewCycles"] = 12,
            ["MaxFixAttempts"] = 2,
            ["CriticStartAfterReviews"] = 5,
            ["LessonsLearnedCommitThreshold"] = 6,
            ["ReviewAfterLessonsLearnedCommit"] = false,
            ["InactivityTimeoutMinutes"] = 30,
            ["AutoCommit"] = true,
            ["TargetedTestRepositoryChanges"] = new Hashtable { ["Mode"] = "Fail" },
            ["CommitMessagePrefix"] = "Review-Loop",
            ["RoleOverrides"] = new Hashtable()
        });
        return path;
    }
}
