using System.Collections;
using System.Management.Automation;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tomlyn;
using Tomlyn.Model;

namespace ReviewLoop;

public static class Profiles
{
    // Keep case-insensitive lookup in one place. TOML itself allows keys which
    // differ only by case. Silently overwriting one would be unsafe for gates.
    static object ConvertValue(object? value)
    {
        if (value is PSObject ps) return ConvertValue(ps.BaseObject);
        if (value is TomlTable table)
        {
            var result = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, item) in table) result.Add(key, ConvertValue(item));
            return result;
        }
        if (value is IDictionary dict)
        {
            var result = new Hashtable(StringComparer.OrdinalIgnoreCase);
            foreach (DictionaryEntry pair in dict) result.Add((string)pair.Key, ConvertValue(pair.Value));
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
        var result = (Hashtable)ConvertValue(TomlSerializer.Deserialize<TomlTable>(File.ReadAllText(path)));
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

    static string Literal(object value) => value switch
    {
        Hashtable map => "{ " + string.Join(", ", map.Keys.Cast<string>().Order(StringComparer.Ordinal)
            .Select(k => JsonSerializer.Serialize(k) + " = " + Literal(map[k]!))) + " }",
        object[] list => "[" + string.Join(", ", list.Select(Literal)) + "]",
        _ => JsonSerializer.Serialize(value)
    };

    static void WriteNew(string path, Hashtable values, Action<string> validate)
    {
        path = Path.GetFullPath(path);
        if (!path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Profile destination must end in .toml");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        string temporary = path + "." + Guid.NewGuid().ToString("N") + ".toml";
        try
        {
            string[] lines = [
                "# ReviewLoop project profile. ReviewBase is pinned on first use.",
                "# Clean passes count on unchanged HEAD. MaxReviewCycles applies to one invocation.",
                "# InactivityTimeoutMinutes limits silence. Set to 0 to disable.",
                "# Each host gate runs before commit. File mutations fail unless explicitly permitted.",
                .. values.Keys.Cast<string>().OrderBy(k => Array.FindIndex(Known, x => x.Equals(k, StringComparison.OrdinalIgnoreCase)))
                    .Select(k => JsonSerializer.Serialize(k) + " = " + Literal(values[k]!))
            ];
            File.WriteAllLines(temporary, lines);
            var parsed = Read(temporary);
            if (!JsonNode.DeepEquals(JsonSerializer.SerializeToNode(values), JsonSerializer.SerializeToNode(parsed)))
                throw new InvalidDataException("Import changed a value. No profile has been installed.");
            validate(temporary);
            File.Move(temporary, path, false);
        }
        finally { File.Delete(temporary); }
    }

    internal static void Import(Engine engine, string source, string destination, string? originalRoot)
    {
        if (!source.EndsWith(".psd1", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Expected a .psd1 input.");
        var values = (Hashtable)ConvertValue(engine.DataFile(Path.GetFullPath(source)));
        if (values["LogRoot"] is string log && !Path.IsPathRooted(Environment.ExpandEnvironmentVariables(log)))
        {
            var directory = Directory.GetParent(Path.GetFullPath(source))!;
            if (originalRoot != null) directory = new DirectoryInfo(originalRoot);
            else if (directory.Name.Equals("profiles", StringComparison.OrdinalIgnoreCase))
                directory = directory.Parent!;
            else if (!File.Exists(Path.Combine(directory.FullName, "CodexReviewLoop.psm1")))
                throw new InvalidDataException("Relative LogRoot needs the original tool directory. Pass --from-root PATH.");
            values["LogRoot"] = Path.GetFullPath(Environment.ExpandEnvironmentVariables(log), directory.FullName);
        }
        WriteNew(destination, values, engine.Validate);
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

    static void CheckLegacyProfiles(Engine engine, string repo)
    {
        foreach (var root in new[] { LegacyRoot(), AppContext.BaseDirectory, Runs.Home }.Distinct())
        {
            if (string.IsNullOrEmpty(root)) continue;
            var old = Path.Combine(root, "profiles");
            if (!Directory.Exists(old)) continue;
            foreach (var file in Directory.EnumerateFiles(old, "*.psd1"))
            {
                var data = (IDictionary)engine.DataFile(file);
                if (data["RepositoryPath"] is not string path) continue;
                var expanded = Environment.ExpandEnvironmentVariables(path);
                if (!Path.IsPathFullyQualified(expanded) || !Directory.Exists(expanded)) continue;
                if (Runs.Same(engine.Root(expanded), repo))
                    throw new InvalidDataException($"Existing project profile {file} needs conversion. Use reviewloop migrate before starting.");
            }
        }
    }

    internal static string Resolve(Engine engine, string repo, string? requested, bool existingOnly)
    {
        string profiles = Path.Combine(Runs.Home, "profiles");
        if (requested is null)
        {
            foreach (string stem in new[] { ".codex-review-loop", Path.Combine(".codex", "review-loop") })
            {
                string local = Path.Combine(repo, stem);
                if (File.Exists(local + ".toml")) return local + ".toml";
                if (File.Exists(local + ".psd1")) throw new InvalidDataException($"Migrate {local}.psd1 before starting.");
            }
            if (Directory.Exists(profiles))
            {
                var match = engine.FindProfile(profiles, repo);
                if (match.Length != 0) return match;
            }
            CheckLegacyProfiles(engine, repo);
            requested = engine.NextProfile(profiles, new DirectoryInfo(repo).Name);
        }
        string path = Path.GetFullPath(requested);
        if (!path.EndsWith(".toml", StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("Use a .toml profile. Convert older files with migrate.");
        if (File.Exists(path)) return path;
        if (existingOnly) throw new FileNotFoundException("Missing profile for recovery.");
        var solutions = Directory.EnumerateFiles(repo).Where(p => Path.GetExtension(p).ToLowerInvariant() is ".sln" or ".slnx").ToList();
        List<object> gates = [];
        if (solutions.Count == 1) gates.Add(new Hashtable {
            ["Name"]="Solution tests", ["FilePath"]="dotnet", ["Arguments"]=new[] { "test", "./" + Path.GetFileName(solutions[0]) }
        });
        gates.Add(new Hashtable { ["Name"]="Git diff check", ["FilePath"]="git", ["Arguments"]=new[] {"diff","--check"} });
        WriteNew(path, new Hashtable {
            ["Name"]=new DirectoryInfo(repo).Name, ["RepositoryPath"]=repo, ["ReviewBase"]="Auto",
            ["LogRoot"]=Path.Combine(Runs.Home, "runs"), ["HostGates"]=gates.ToArray(),
            ["ReviewerInstructions"]="", ["CleanPassesRequired"]=2, ["MaxReviewCycles"]=12,
            ["MaxFixAttempts"]=2, ["CriticStartAfterReviews"]=5, ["LessonsLearnedCommitThreshold"]=6,
            ["ReviewAfterLessonsLearnedCommit"]=false, ["InactivityTimeoutMinutes"]=30, ["AutoCommit"]=true,
            ["TargetedTestRepositoryChanges"]=new Hashtable { ["Mode"]="Fail" }, ["CommitMessagePrefix"]="Review-Loop",
            ["RoleOverrides"]=new Hashtable()
        }, engine.Validate);
        return path;
    }
}
