using System.Collections;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReviewLoop;

internal sealed partial record HostGate(string Name, string FilePath, string[] Arguments, ChangePolicy RepositoryChanges);
internal sealed record ChangePolicy(string Mode, string[] PathRegex)
{
    internal static readonly ChangePolicy Fail = new("Fail", []);
    static RegexOptions Options => RegexOptions.CultureInvariant |
        (OperatingSystem.IsWindows() ? RegexOptions.IgnoreCase : RegexOptions.None);

    internal static ChangePolicy Parse(object? value, bool targeted)
    {
        if (value is null) return Fail;
        if (value is not Hashtable map || map["Mode"] is not string mode ||
            map.Keys.Cast<string>().Any(k => !k.Equals("Mode", StringComparison.OrdinalIgnoreCase) &&
                !k.Equals("PathRegex", StringComparison.OrdinalIgnoreCase)))
            throw new InvalidDataException("Invalid RepositoryChanges policy. Specify a Mode and only supported keys.");

        if (!map.ContainsKey("PathRegex"))
        {
            if (mode.Equals("Fail", StringComparison.OrdinalIgnoreCase)) return Fail;
            if (mode.Equals("RestoreAll", StringComparison.OrdinalIgnoreCase)) return new("RestoreAll", []);
        }
        if (targeted || !mode.Equals("RestoreMatching", StringComparison.OrdinalIgnoreCase) ||
            map["PathRegex"] is not object[] { Length: > 0 } source ||
            source.Any(item => item is not string pattern || string.IsNullOrWhiteSpace(pattern)))
            throw new InvalidDataException(targeted
                ? "TargetedTestRepositoryChanges only supports Fail or RestoreAll without PathRegex."
                : "Only RestoreMatching accepts and requires a nonempty list of PathRegex strings.");
        var patterns = source.Cast<string>().ToArray();
        foreach (var pattern in patterns) _ = new Regex(pattern, Options, TimeSpan.FromSeconds(1));
        return new("RestoreMatching", patterns);
    }

    internal bool Allows(string path) => Mode == "RestoreAll" ||
        Mode == "RestoreMatching" && PathRegex.Any(p =>
            Regex.IsMatch(path.Replace(Path.DirectorySeparatorChar, '/'), p, Options, TimeSpan.FromSeconds(1)));
}

internal sealed record RoleModel(string Model, string Thinking);
internal sealed record ModelSettings(string Tier, string Source, Dictionary<string, RoleModel> Roles);

internal sealed partial class Configuration
{
    internal string ConfigPath { get; }
    internal string Name { get; }
    internal string ReviewBase { get; }
    internal string ReviewerInstructions { get; }
    internal string LogRoot { get; }
    readonly string? repositoryPath;
    internal string? ModelTier { get; }
    internal int CleanPassesRequired => live.CleanPassesRequired;
    internal int MaxReviewCycles => live.MaxReviewCycles;
    internal int CriticStartAfterReviews => live.CriticStartAfterReviews;
    internal int LessonsLearnedCommitThreshold => live.LessonsLearnedCommitThreshold;
    internal bool ReviewAfterLessonsLearnedCommit => live.ReviewAfterLessonsLearnedCommit;
    internal int MaxFixAttempts => live.MaxFixAttempts;
    internal int InactivityTimeoutMinutes => live.InactivityTimeoutMinutes;
    internal long InactivityTimeoutSeconds => Math.Max(0L, InactivityTimeoutMinutes * 60L);
    internal bool AutoCommit => live.AutoCommit;
    internal string CommitMessagePrefix => live.CommitMessagePrefix;
    internal HostGate[] HostGates => live.HostGates;
    internal ChangePolicy TargetedTestRepositoryChanges => live.TargetedTestRepositoryChanges;

    // Only this snapshot changes at a safe boundary. Do not mix values from
    // different reads if a profile is replaced while a run is in progress.
    sealed record Live(int CleanPassesRequired, int MaxReviewCycles, int CriticStartAfterReviews,
        int LessonsLearnedCommitThreshold, bool ReviewAfterLessonsLearnedCommit, int MaxFixAttempts,
        int InactivityTimeoutMinutes, ChangePolicy TargetedTestRepositoryChanges, bool AutoCommit,
        string CommitMessagePrefix, HostGate[] HostGates, Dictionary<string, RoleModel> Roles,
        Dictionary<string, RoleModel> RoleOverrides);
    Live live;

    static string Line(object? value, string name) =>
        value is string s && !string.IsNullOrWhiteSpace(s) && s.IndexOfAny(['\r', '\n', '\0']) < 0
            ? s : throw new InvalidDataException($"{name} must be one non-empty line.");

    static HostGate ParseGate(object? value)
    {
        if (value is not Hashtable gate || gate["Arguments"] is not object[] arguments ||
            arguments.Any(a => a is not string and not long and not int and not bool))
            throw new InvalidDataException("Every host gate requires a Name, FilePath and Arguments list.");
        return new(Line(gate["Name"], "Host gate Name"), Line(gate["FilePath"], "Host gate FilePath"),
            arguments.Select(a => a.ToString()!).ToArray(), ChangePolicy.Parse(gate["RepositoryChanges"], false));
    }

    internal static Configuration Load(string path, string? repo = null) =>
        new(Path.GetFullPath(path), Profiles.Read(path), repo);

    internal Configuration(string path, Hashtable data, string? repo)
    {
        int Number(string key, int fallback, bool nonNegative = false)
        {
            var value = data[key] ?? fallback;
            long number = value switch
            {
                int n => n,
                long n => n,
                string s when !nonNegative && int.TryParse(s, out int n) => n,
                _ => throw new InvalidDataException($"{key} must be an integer.")
            };
            if (number > int.MaxValue || number < (nonNegative ? 0L : int.MinValue))
                throw new InvalidDataException($"{key} is outside the permitted range.");
            return (int)number;
        }
        bool Flag(string key, bool fallback) => (data[key] ?? fallback) is bool value
            ? value : throw new InvalidDataException($"{key} must be a boolean.");

        ConfigPath = path;
        Name = Line(data["Name"], "Name");
        if (Name is "." or ".." || Name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
            throw new InvalidDataException("Name must be a safe directory name.");
        if (data["RepositoryPath"] is { } binding)
        {
            if (binding is not string configured)
                throw new InvalidDataException("RepositoryPath must be a string.");
            repositoryPath = configured;
            if (!string.IsNullOrWhiteSpace(configured))
            {
                if (!Path.IsPathFullyQualified(Environment.ExpandEnvironmentVariables(configured)))
                    throw new InvalidDataException("RepositoryPath must be absolute.");
                if (repo != null && !Profiles.MatchesRepository(configured, repo))
                    throw new InvalidDataException($"Profile '{path}' belongs to repository '{configured}', not '{repo}'.");
            }
        }
        ReviewBase = Line(data["ReviewBase"], "ReviewBase");
        ReviewerInstructions = (data["ReviewerInstructions"] ?? "") as string
            ?? throw new InvalidDataException("ReviewerInstructions must be a string.");
        var root = Environment.ExpandEnvironmentVariables(Line(data["LogRoot"], "LogRoot"));
        LogRoot = Path.Combine(Path.GetFullPath(root, Path.GetDirectoryName(path)!), "reviewloop-vNext");
        if (data["ModelTier"] is { } tier) ModelTier = ValidateTier(tier);

        // Validate legacy CriticInterval even when an explicit threshold wins.
        int legacy = Number("CriticInterval", 5, true);
        var gates = data["HostGates"] switch
        {
            object[] entries => entries.Select(ParseGate).ToArray(),
            Hashtable single => [ParseGate(single)],
            _ => throw new InvalidDataException("HostGates must be a list of tables.")
        };
        live = new(Number("CleanPassesRequired", 2), Number("MaxReviewCycles", 12),
            Number("CriticStartAfterReviews", legacy == 0 ? 0 : 5, true),
            Number("LessonsLearnedCommitThreshold", 6), Flag("ReviewAfterLessonsLearnedCommit", false),
            Number("MaxFixAttempts", 2), Number("InactivityTimeoutMinutes", 30),
            ChangePolicy.Parse(data["TargetedTestRepositoryChanges"], true), Flag("AutoCommit", true),
            Line(data["CommitMessagePrefix"] ?? "Review-Loop", "CommitMessagePrefix"), gates,
            ParseRoles(data["Roles"], true), ParseRoles(data["RoleOverrides"], false));
    }

    internal void Reload(Action<string>? log = null)
    {
        for (int attempt = 1; ; attempt++)
        {
            Live next;
            try { next = Load(ConfigPath).live; }
            catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or
                UnauthorizedAccessException or Tomlyn.TomlException)
            {
                if (attempt == 3)
                    throw new InvalidDataException($"The active profile could not be reloaded. Correct '{ConfigPath}' and resume. {ex.Message}", ex);
                Thread.Sleep(100);
                continue;
            }
            var before = live;
            live = next;
            if (log != null) DescribeChanges(before, next, log);
            return;
        }
    }

    static void DescribeChanges(Live old, Live next, Action<string> log)
    {
        List<string> changes = [];
        void Changed(string name, object before, object after)
        {
            if (!Equals(before, after)) changes.Add($"{name}: {before} -> {after}");
        }
        Changed(nameof(CleanPassesRequired), old.CleanPassesRequired, next.CleanPassesRequired);
        Changed(nameof(MaxReviewCycles), old.MaxReviewCycles, next.MaxReviewCycles);
        Changed(nameof(CriticStartAfterReviews), old.CriticStartAfterReviews, next.CriticStartAfterReviews);
        Changed(nameof(LessonsLearnedCommitThreshold), old.LessonsLearnedCommitThreshold, next.LessonsLearnedCommitThreshold);
        Changed(nameof(ReviewAfterLessonsLearnedCommit), old.ReviewAfterLessonsLearnedCommit, next.ReviewAfterLessonsLearnedCommit);
        Changed(nameof(MaxFixAttempts), old.MaxFixAttempts, next.MaxFixAttempts);
        Changed(nameof(InactivityTimeoutMinutes), old.InactivityTimeoutMinutes, next.InactivityTimeoutMinutes);
        Changed(nameof(TargetedTestRepositoryChanges), old.TargetedTestRepositoryChanges.Mode, next.TargetedTestRepositoryChanges.Mode);
        Changed(nameof(AutoCommit), old.AutoCommit ? "enabled" : "disabled", next.AutoCommit ? "enabled" : "disabled");
        if (old.CommitMessagePrefix != next.CommitMessagePrefix) changes.Add("CommitMessagePrefix updated");
        if (JsonSerializer.Serialize(old.HostGates) != JsonSerializer.Serialize(next.HostGates))
        {
            changes.Add("HostGates:");
            foreach (var (title, gates) in new[] { ("Before", old.HostGates), ("After", next.HostGates) })
            {
                changes.Add(title + ":");
                if (gates.Length == 0) changes.Add("(none)");
                foreach (var gate in gates)
                {
                    var tokens = new[] { gate.FilePath }.Concat(gate.Arguments);
                    var command = string.Join(" ", tokens.Select(s => s.Length > 0 && !Regex.IsMatch(s, @"[\s'""]")
                        ? s : "'" + s.Replace("'", "''") + "'"));
                    changes.Add($"{gate.Name}: {command}");
                }
            }
        }
        foreach (var (left, right) in new[] { (old.Roles, next.Roles), (old.RoleOverrides, next.RoleOverrides) })
        {
            static string Display(RoleModel? pair) => pair == null ? "not configured" : $"{pair.Model}/{pair.Thinking}";
            foreach (var key in left.Keys.Union(right.Keys, StringComparer.OrdinalIgnoreCase).Order())
                Changed(key, Display(left.GetValueOrDefault(key)), Display(right.GetValueOrDefault(key)));
        }
        if (changes.Count == 0) return;
        log("Reloaded live profile settings");
        foreach (var change in changes) log(Safe.Text(change));
    }

    internal string Fingerprint(string reviewBase, string? reviewerInstructions, string taskContext)
    {
        // Fingerprint the same fixed values the invocation actually uses,
        // even if the file is replaced during preflight.
        var pinned = new
        {
            ConfigPath,
            Name,
            RepositoryPath = repositoryPath,
            LogRoot,
            ReviewBase = reviewBase,
            ReviewerInstructions = reviewerInstructions ?? ReviewerInstructions,
            TaskContext = taskContext,
            Version = typeof(Configuration).Assembly.ManifestModule.ModuleVersionId
        };
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(pinned));
        foreach (var folder in new[] { "prompts", "schemas" })
        {
            var root = Path.Combine(AppContext.BaseDirectory, folder);
            foreach (var file in Directory.EnumerateFiles(root).Order(StringComparer.Ordinal))
            {
                hash.AppendData(Encoding.UTF8.GetBytes(folder + "/" + Path.GetFileName(file) + "\n"));
                hash.AppendData(SHA256.HashData(File.ReadAllBytes(file)));
            }
        }
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }
}
