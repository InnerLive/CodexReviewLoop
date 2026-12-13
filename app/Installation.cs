using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace ReviewLoop;

internal static class Installation
{
    const string Start = "<!-- codex-smallest-complete-work:start -->";
    const string End = "<!-- codex-smallest-complete-work:end -->";
    static readonly UTF8Encoding Utf8 = new(false, true);

    static string Home()
    {
        var path = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (string.IsNullOrEmpty(path)) throw new DirectoryNotFoundException("The user home directory is unavailable.");
        return path;
    }

    internal static void Install(bool agreements, string? skillsPath = null)
    {
        string package = Path.TrimEndingDirectorySeparator(AppContext.BaseDirectory);
        if (agreements)
        {
            string? configured = Environment.GetEnvironmentVariable("CODEX_HOME");
            var directory = string.IsNullOrWhiteSpace(configured) ? Path.Combine(Home(), ".codex") : Path.GetFullPath(configured);
            Agreements(package, directory, Console.Error.WriteLine);
            return;
        }

        // Capture the old installation before replacing the default binding.
        if (skillsPath == null && Profiles.LegacyRoot() is { Length: > 0 } previous)
        {
            Directory.CreateDirectory(Runs.Home);
            Write(Path.Combine(Runs.Home, "legacy-root.txt"), previous);
        }
        Skills(package, skillsPath ?? Path.Combine(Home(), ".agents", "skills"));
    }

    internal static void Skills(string package, string destination)
    {
        var executable = Path.Combine(package, OperatingSystem.IsWindows() ? "reviewloop.exe" : "reviewloop");
        if (!File.Exists(executable)) throw new FileNotFoundException("Missing package executable.", executable);
        // Always bind to the installed package, independent of the current
        // directory, Git checkout or linked worktree of the caller.
        var manifests = new[] { "prompting", "review-loop" }.Select(name =>
            (Name: name, Content: File.ReadAllText(Path.Combine(package, "skills", name, "SKILL.md"), Utf8))).ToArray();
        foreach (var manifest in manifests)
        {
            var directory = Directory.CreateDirectory(Path.Combine(destination, manifest.Name)).FullName;
            Write(Path.Combine(directory, "SKILL.md"), manifest.Content);
            if (manifest.Name == "review-loop")
                Write(Path.Combine(directory, "installation.json"),
                    JsonSerializer.Serialize(new { repositoryPath = package, executablePath = executable }) + Environment.NewLine);
            Console.WriteLine($"Updated {directory}");
        }
    }

    internal static void Agreements(string package, string directory, Action<string> warn)
    {
        var rules = File.ReadAllText(Path.Combine(package, "docs", "smallest-complete-work.md"), Utf8);
        var path = Path.Combine(directory, "AGENTS.md");
        if (Directory.Exists(path)) throw new InvalidDataException($"AGENTS.md is a directory: {path}");
        var existing = File.Exists(path) ? File.ReadAllText(path, Utf8) : "";
        var text = WithAgreements(rules, existing);
        Directory.CreateDirectory(directory);
        Write(path, text);

        var globalOverride = Path.Combine(directory, "AGENTS.override.md");
        if (File.Exists(globalOverride) && !string.IsNullOrWhiteSpace(File.ReadAllText(globalOverride, Utf8)))
            warn("A non-empty global AGENTS.override.md takes precedence over AGENTS.md. Codex will not load these rules until the override is removed or emptied.");
        Console.WriteLine($"Updated {path}");
    }

    internal static string WithAgreements(string rules, string current)
    {
        // Recognize only standalone marker lines. Refuse partial or nested
        // blocks before touching any user-authored text.
        var pattern = $@"[ \t]*{Regex.Escape(Start)}[ \t]*\r?\n.*?^[ \t]*{Regex.Escape(End)}[ \t]*(?:\r?\n|\z)";
        var options = RegexOptions.Singleline | RegexOptions.Multiline;
        var timeout = TimeSpan.FromSeconds(1);
        static int Count(string text, string marker) => text.Split(marker, StringSplitOptions.None).Length - 1;
        if (Count(rules, Start) != 1 || Count(rules, End) != 1 ||
            !Regex.IsMatch(rules, @"\A" + pattern + @"\z", options, timeout))
            throw new InvalidDataException("Expected exactly one managed block in the bundled rules.");
        if (Count(current, Start) != Count(current, End))
            throw new InvalidDataException("AGENTS.md has an incomplete managed block. Repair the markers and retry.");
        var blocks = new Regex("^" + pattern, options, timeout);
        if (blocks.Count(current) != Count(current, Start))
            throw new InvalidDataException("AGENTS.md has malformed or nested managed markers.");
        string remaining = blocks.Replace(current, "").TrimStart('\r', '\n');
        var newline = current.Contains("\r\n") ? "\r\n" : current.Contains('\n') ? "\n" : Environment.NewLine;
        var normalized = rules.ReplaceLineEndings(newline).TrimEnd('\r', '\n') + newline;
        return remaining.Length == 0 ? normalized : normalized + newline + remaining;
    }

    static void Write(string path, string content)
    {
        if (new FileInfo(path).LinkTarget != null)
        {
            // Keep an existing user-managed symlink intact.
            File.WriteAllText(path, content, Utf8);
            return;
        }
        string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, content, Utf8);
            if (!OperatingSystem.IsWindows() && File.Exists(path))
                File.SetUnixFileMode(temp, File.GetUnixFileMode(path));
            File.Move(temp, path, true);
        }
        finally { File.Delete(temp); }
    }
}
