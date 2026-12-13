using System.Text.Json.Nodes;

namespace ReviewLoop;

internal sealed partial class Repository
{
    static JsonObject Object(JsonObject node, string key) =>
        node[key]?.AsObject() ?? throw new InvalidDataException("Missing " + key + ".");

    static void CopyFile(string from, string to)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(to)!);
        File.Copy(from, to);
        if (!OperatingSystem.IsWindows()) File.SetUnixFileMode(to, File.GetUnixFileMode(from));
    }

    public JsonObject Backup(string directory)
    {
        var baseline = Snapshot();
        var root = Path.Combine(Path.GetFullPath(directory), "repository-backups", Guid.NewGuid().ToString("N"));
        if (root.StartsWith(Root + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new InvalidOperationException("Keep the recovery directory outside the reviewed worktree.");
        Directory.CreateDirectory(root);
        var index = GitPath("index");
        var savedIndex = Path.Combine(root, "index");
        CopyFile(index, savedIndex);
        var files = Object(baseline, "Files");
        foreach (var (path, entry) in files)
        {
            if (entry!.GetValue<string>() == "missing") continue;
            CopyFile(CheckedPath(Root, path), CheckedPath(root, "files/" + path));
        }
        var manifest = new JsonObject
        {
            ["SchemaVersion"] = "1.0",
            ["RepoPath"] = Root,
            ["Snapshot"] = baseline,
            ["IndexSha256"] = FileHash(savedIndex)
        };
        var file = Path.Combine(root, "manifest.json");
        Checkpoint.Write(file, manifest, replace: false);
        var backup = new JsonObject
        {
            ["Manifest"] = file,
            ["Hash"] = FileHash(file),
            ["Snapshot"] = baseline.DeepClone()
        };
        ValidateBackup(backup);
        AssertUnchanged(baseline);
        return backup;
    }

    public void ValidateBackup(JsonObject backup)
    {
        var file = Required(backup, "Manifest");
        var root = Path.GetDirectoryName(file)!;
        if (!Path.IsPathFullyQualified(file) || Path.GetFileName(file) != "manifest.json" ||
            new DirectoryInfo(root).LinkTarget != null || new FileInfo(file).LinkTarget != null ||
            FileHash(file) != Required(backup, "Hash"))
            throw new InvalidDataException("The repository backup manifest failed its integrity check.");
        var manifest = JsonNode.Parse(File.ReadAllBytes(file))!.AsObject();
        var baseline = Object(backup, "Snapshot");
        if (Required(manifest, "RepoPath") != Root || Required(manifest, "SchemaVersion") != "1.0" ||
            !JsonNode.DeepEquals(manifest["Snapshot"], baseline) ||
            FileHash(CheckedPath(root, "index")) != Required(manifest, "IndexSha256"))
            throw new InvalidDataException("The backup snapshot or index changed.");
        foreach (var (path, entry) in Object(baseline, "Files"))
        {
            var saved = CheckedPath(root, "files/" + path);
            if (Descriptor(saved) != entry!.GetValue<string>())
                throw new InvalidDataException("The repository backup file changed: " + path);
        }
    }

    static Dictionary<string, string[]> RefMap(JsonObject snapshot) =>
        Values(ProtectedSnapshot(snapshot)["Refs"]).Select(row => row.Split(' ', 3))
            .ToDictionary(parts => parts[0], StringComparer.Ordinal);

    void RestoreRefs(JsonObject baseline, JsonObject current)
    {
        var original = RefMap(baseline);
        var now = RefMap(current);
        foreach (var (name, entry) in now)
            if (!original.ContainsKey(name))
                Write("update-ref", "--no-deref", "-d", name, entry[1]);
        foreach (var (name, entry) in original)
        {
            var actual = now.GetValueOrDefault(name);
            if (actual != null && actual.SequenceEqual(entry)) continue;
            if (entry[2].Length > 0) Write("symbolic-ref", name, entry[2]);
            else Write("update-ref", "--no-deref", name, entry[1], actual?[1] ?? new string('0', entry[1].Length));
        }
        var headRef = Required(baseline, "HeadRef");
        if (headRef.Length > 0) Write("symbolic-ref", "HEAD", headRef);
        else Write("update-ref", "--no-deref", "HEAD", Required(baseline, "Head"));
    }

    // Only the native Reviewer and Critic own a disposable analysis window.
    // Gates and interrupted Fixers must never take this full restoration path.
    public void Restore(JsonObject backup)
    {
        ValidateBackup(backup);
        var baseline = Object(backup, "Snapshot");
        var saved = Path.GetDirectoryName(Required(backup, "Manifest"))!;
        var current = Snapshot();
        if (JsonNode.DeepEquals(current, baseline)) return;
        var head = Required(baseline, "Head");
        if (Resolve(head) != head) throw new InvalidOperationException("The original HEAD cannot be resolved.");
        var files = Object(baseline, "Files");
        foreach (var (path, _) in files) CheckedPath(Root, path);
        // Keep a finite list before changing HEAD. Never run a broad git clean.
        var changed = Paths("diff", "--name-only", "-z", "--no-renames", head, "--").Union(Untracked()).ToArray();
        AssertUnchanged(current);
        RestoreRefs(baseline, current);
        Write("reset", "--hard", head);
        var remaining = Untracked();
        if (remaining.Except(changed, StringComparer.Ordinal).Any())
            throw new InvalidOperationException("Unexpected file appeared during repository recovery.");
        foreach (var path in remaining) File.Delete(CheckedPath(Root, path));
        foreach (var (path, entry) in files) RestoreFile(saved, path, entry!.GetValue<string>());
        var index = GitPath("index");
        var temp = index + ".lock";
        using (var target = File.Open(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            try
            {
                using var source = File.OpenRead(Path.Combine(saved, "index"));
                source.CopyTo(target);
                target.Flush(true);
            }
            catch { target.Dispose(); File.Delete(temp); throw; }
        }
        try { File.Move(temp, index, true); }
        finally { File.Delete(temp); }
        AssertUnchanged(baseline);
    }

    void RestoreFile(string saved, string path, string descriptor)
    {
        var destination = CheckedPath(Root, path);
        if (descriptor == "missing") { File.Delete(destination); return; }
        var source = CheckedPath(saved, "files/" + path);
        if (Descriptor(source) != descriptor) throw new InvalidDataException("Backup data changed: " + path);
        var temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            CopyFile(source, temp);
            if (Descriptor(temp) != descriptor) throw new InvalidDataException("Backup copy failed: " + path);
            File.Move(temp, destination, true);
        }
        finally { File.Delete(temp); }
    }

    internal void RequireCleanIndex()
    {
        if (Invoke("diff", "--cached", "--quiet", "--ignore-submodules=none", "HEAD", "--").ExitCode != 0)
            throw new InvalidOperationException("A gate requires a clean index. The staged candidate has been preserved.");
    }

    internal static string[] GateMutations(JsonObject baseline, JsonObject observed)
    {
        Check(baseline, observed, IdentityFields);
        Check(baseline, observed, "IndexFingerprint");
        var before = Object(baseline, "Files");
        var after = Object(observed, "Files");
        return before.Select(pair => pair.Key).Union(after.Select(pair => pair.Key), StringComparer.Ordinal)
            .Where(path => !JsonNode.DeepEquals(before[path], after[path])).ToArray();
    }

    // A missing descriptor denotes a clean path. For a tracked file that
    // means the Git version, whereas an untracked addition must be removed.
    internal void RestoreGate(JsonObject backup, JsonObject observed)
    {
        ValidateBackup(backup);
        var baseline = Object(backup, "Snapshot");
        var saved = Path.GetDirectoryName(Required(backup, "Manifest"))!;
        var before = Object(baseline, "Files");
        var after = Object(observed, "Files");
        var current = Snapshot();
        RequireCleanIndex();
        var restore = GateMutations(baseline, current);
        var approved = GateMutations(baseline, observed).ToHashSet(StringComparer.Ordinal);
        var tracked = new HashSet<string>(StringComparer.Ordinal);
        foreach (var path in restore)
        {
            if (!approved.Contains(path) || !JsonNode.DeepEquals(current["Files"]![path], after[path]))
                throw new InvalidOperationException("A file changed after the gate observation: " + path);
            CheckedPath(Root, path);
            var entry = Git("ls-tree", "HEAD", "--", path);
            if (entry.Length == 0) continue;
            if (!entry.StartsWith("100644 blob ", StringComparison.Ordinal) &&
                !entry.StartsWith("100755 blob ", StringComparison.Ordinal))
                throw new InvalidOperationException("Cannot restore a special Git entry: " + path);
            tracked.Add(path);
        }
        AssertUnchanged(current);
        foreach (var path in restore)
        {
            if (after[path] is { } recorded && recorded.GetValue<string>() != Descriptor(CheckedPath(Root, path)))
                throw new InvalidOperationException("Gate recovery encountered an intervening edit: " + path);
            if (before[path] is { } entry) RestoreFile(saved, path, entry.GetValue<string>());
            else if (tracked.Contains(path)) Write("restore", "--source=HEAD", "--worktree", "--", path);
            else File.Delete(CheckedPath(Root, path));
        }
        AssertUnchanged(baseline);
    }
}
