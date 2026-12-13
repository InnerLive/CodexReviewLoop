using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReviewLoop;

// The lease protects against other workers. All transitions also check Git
// evidence because editors, hooks and other tools do not participate in it.
internal sealed partial class Repository
{
    readonly GitClient git = new("git", ProcessRunner.CheckCommandLine);
    public string Root { get; }
    public string Head => Git("rev-parse", "--verify", "HEAD");
    public string Branch => Git("branch", "--show-current");
    public string AutomaticBase => new ReviewBase(git, Root).Select();
    public bool Clean => Status().Length == 0;
    public string Resolve(string revision) => Git("rev-parse", "--verify", "--end-of-options", revision + "^{commit}");
    string Status() => Git("status", "--porcelain=v1", "--untracked-files=all", "--ignore-submodules=none");
    string GitPath(string name) => Path.GetFullPath(Git("rev-parse", "--git-path", name), Root);
    string LeasePath => GitPath("codex-review-loop.lock");

    public Repository(string path)
    {
        Root = Path.GetFullPath(path);
        if (!Directory.Exists(Root)) throw new DirectoryNotFoundException(Root);
        var top = Git("rev-parse", "--show-toplevel");
        if (!Path.IsPathFullyQualified(top) || top.Contains('\uFFFD'))
            throw new InvalidDataException("Unable to establish the Git worktree root.");
        Root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(top));
    }

    GitResult Invoke(params string[] args) => git.Run(["--no-optional-locks", "-C", Root, .. args]);

    // Only read-only/idempotent plumbing may be retried.
    GitResult Query(params string[] args)
    {
        var result = Invoke(args);
        if (result.ExitCode == 0) return result;
        Thread.Sleep(100);
        result = Invoke(args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {args[0]} failed: {Safe.Text(result.Stderr.Trim())}");
        return result;
    }

    public string Git(params string[] args) => Query(args).Stdout.TrimEnd('\n', '\r');

    void Write(params string[] args)
    {
        var result = Invoke(args);
        if (result.ExitCode != 0)
            throw new InvalidOperationException($"git {args[0]} failed: {Safe.Text(result.Stderr.Trim())}");
    }

    public Lease Acquire(bool dryRun = false)
    {
        var path = LeasePath;
        if (dryRun && !File.Exists(path))
            throw new InvalidOperationException("Dry run requires an existing repository lease.");
        try
        {
            var file = File.Open(path, dryRun ? FileMode.Open : FileMode.OpenOrCreate,
                dryRun ? FileAccess.Read : FileAccess.ReadWrite, FileShare.None);
            return new Lease(file, !dryRun);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException("Repository lease unavailable. Check for another review loop. Do not delete the lock file.", e);
        }
    }

    public static string LeaseStatus(string repoPath, bool distinguishMissing = false)
    {
        try
        {
            var path = new Repository(repoPath).LeasePath;
            try
            {
                using var file = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.None);
                return "free";
            }
            catch (FileNotFoundException) { return distinguishMissing ? "missing" : "free"; }
            catch (IOException e) when ((e.HResult & 0xffff) is 32 or 33 or 11 or 35) { return "held"; }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidOperationException
            or System.ComponentModel.Win32Exception or InvalidDataException or ArgumentException)
        { }
        return "unknown";
    }

    internal sealed class Lease : IDisposable
    {
        [DllImport("kernel32.dll")]
        static extern uint SetThreadExecutionState(uint flags);

        internal const uint Continuous = 0x80000000;
        internal const uint RequiredFlags = Continuous | 0x00000001;
        internal bool SystemAwake { get; }
        readonly FileStream file;
        public Lease(FileStream file, bool keepAwake)
        {
            this.file = file;
            SystemAwake = keepAwake && OperatingSystem.IsWindows() && SetThreadExecutionState(RequiredFlags) != 0;
        }
        public void Dispose()
        {
            try { if (SystemAwake) SetThreadExecutionState(Continuous); }
            finally { file.Dispose(); }
        }
    }

    static string FileHash(string path)
    {
        using var stream = File.OpenRead(path);
        return Convert.ToHexString(SHA256.HashData(stream));
    }

    static string Required(JsonNode node, string key) =>
        node[key]?.GetValue<string>() ?? throw new InvalidDataException("Missing " + key + ".");
    static string[] Values(JsonNode? node) =>
        node?.Deserialize<string[]>() ?? throw new InvalidDataException("Missing repository inventory.");
    static string RefHash(IEnumerable<string> refs) =>
        Checkpoint.Hash(string.Join('\n', refs.Select(row => string.Join(' ', row.Split(' ', 3).Take(2)))
            .Order(StringComparer.InvariantCultureIgnoreCase)));

    static string[] ProtectedRefs(IEnumerable<string> rows) =>
        rows.Where(row => !row.StartsWith("refs/codex/turn-diffs/", StringComparison.Ordinal)).ToArray();

    // A retained snapshot may include Codex turn-diff captures. Validate the
    // complete original two-field hash before excluding those transient rows.
    // Never edit the original evidence or infer rows from a fingerprint alone.
    static JsonObject ProtectedSnapshot(JsonObject captured)
    {
        if (captured["Refs"] == null || captured["RefsFingerprint"] == null)
            throw new InvalidOperationException("Missing repository ref inventory or fingerprint.");
        var rows = Values(captured["Refs"]);
        if (RefHash(rows) != Required(captured, "RefsFingerprint"))
            throw new InvalidDataException("Captured ref inventory does not match its fingerprint.");
        var refs = ProtectedRefs(rows);
        if (refs.Length == rows.Length) return captured;
        var view = captured.DeepClone().AsObject();
        view["Refs"] = Checkpoint.Node(refs);
        view["RefsFingerprint"] = RefHash(refs);
        return view;
    }

    string[] Refs()
    {
        var result = Query("for-each-ref", "--sort=refname", "--format=%(refname) %(objectname) %(symref)");
        if (result.Stderr.Length != 0 || result.Stdout.Contains('\uFFFD'))
            throw new InvalidDataException("Incomplete Git ref inventory.");
        return ProtectedRefs(result.Lines);
    }

    string[] Paths(params string[] args)
    {
        var raw = Query(args).Stdout;
        if (raw.Length > 0 && !raw.EndsWith('\0')) throw new InvalidDataException("Incomplete Git path list.");
        var paths = raw.Split('\0', StringSplitOptions.RemoveEmptyEntries);
        foreach (var path in paths) CheckedPath(Root, path);
        return paths;
    }

    static string CheckedPath(string root, string path)
    {
        if (path.Length == 0 || Path.IsPathRooted(path) || path.Contains('\uFFFD') || path.Contains('\\') ||
            path != path.Trim() || (OperatingSystem.IsWindows() && path.Contains(':')))
            throw new InvalidDataException($"Unsafe Git path: {path}");
        var result = root;
        foreach (var part in path.Split('/'))
        {
            if (part is "" or "." or ".." || part.Equals(".git", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException($"Unsupported repository path: {path}");
            result = Path.Combine(result, part);
            FileSystemInfo entry = Directory.Exists(result) ? new DirectoryInfo(result) : new FileInfo(result);
            if (entry.LinkTarget != null || (entry.Exists && entry.Attributes.HasFlag(FileAttributes.ReparsePoint)))
                throw new InvalidDataException($"Reparse point in repository path: {path}");
        }
        if (Directory.Exists(result)) throw new InvalidDataException($"Directory or submodule in repository changes: {path}");
        return result;
    }

    string[] Untracked() => Paths("ls-files", "-z", "--others", "--exclude-standard");

    string[] Changed() => Paths("diff", "--name-only", "-z", "--no-renames", "--ignore-submodules=none", "HEAD", "--")
        .Union(Untracked(), StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();

    public string Patch()
    {
        var patch = new StringBuilder(Query("diff", "--binary", "--no-ext-diff", "--no-textconv",
            "--no-renames", "--unified=80", "HEAD", "--").Stdout);
        foreach (var path in Untracked())
        {
            var result = Invoke("diff", "--binary", "--no-index", "--no-ext-diff", "--no-textconv",
                "--no-renames", "--unified=80", "--", "/dev/null", path);
            if (result.ExitCode is not (0 or 1)) throw new IOException("Cannot inspect untracked file " + path);
            patch.Append(result.Stdout);
        }
        return patch.ToString();
    }

    static string Descriptor(string path)
    {
        if (!File.Exists(path)) return "missing";
        var mode = OperatingSystem.IsWindows() ? 0 : (int)File.GetUnixFileMode(path);
        return $"{mode}:{FileHash(path)}";
    }

    string HeadRef()
    {
        var result = Invoke("symbolic-ref", "--quiet", "HEAD");
        if (result.ExitCode is not (0 or 1)) throw new IOException("Cannot inspect symbolic HEAD.");
        return result.Stdout.Trim();
    }

    // Hash file bytes and modes, not console-decoded diff text. New paths
    // retain the same identity when staged. Track index-only edits separately.
    public JsonObject Snapshot()
    {
        var head = Head;
        var headRef = HeadRef();
        var refs = Refs();
        var indexRows = Query("ls-files", "--stage", "-v", "-z").Stdout;
        if (indexRows.Contains('\uFFFD')) throw new InvalidDataException("Undecodable Git index path.");
        if (indexRows.Contains(" 160000 ", StringComparison.Ordinal) &&
            Query("diff", "--cached", "--raw", "--no-renames", "--ignore-submodules=none", "-z", "HEAD", "--")
                .Stdout.Split('\0').Any(row => row.StartsWith(':') && row.Contains(" 160000 ", StringComparison.Ordinal)))
            throw new InvalidDataException("Cannot preserve a staged submodule change.");
        var index = Checkpoint.Hash(indexRows);
        var paths = Changed();
        var files = new JsonObject();
        foreach (var path in paths) files[path] = Descriptor(CheckedPath(Root, path));
        var fingerprint = Checkpoint.Hash(files.Count == 0 ? "" : files.ToJsonString());
        var branch = headRef.StartsWith("refs/heads/", StringComparison.Ordinal) ? headRef[11..] : Branch;
        if (head != Head || headRef != HeadRef()) throw new IOException("HEAD changed while capturing repository evidence.");
        return new JsonObject
        {
            ["Head"] = head,
            ["Branch"] = branch,
            ["HeadRef"] = headRef,
            ["Refs"] = JsonSerializer.SerializeToNode(refs),
            ["RefsFingerprint"] = RefHash(refs),
            ["IndexFingerprint"] = index,
            ["Fingerprint"] = fingerprint,
            ["WorktreeFingerprint"] = fingerprint,
            ["Paths"] = JsonSerializer.SerializeToNode(paths),
            ["Files"] = files
        };
    }

    static readonly string[] IdentityFields = ["Head", "HeadRef", "Branch", "RefsFingerprint", "Refs"];
    static void Check(JsonObject before, JsonObject after, params string[] fields)
    {
        if (fields.Contains("Refs"))
        {
            before = ProtectedSnapshot(before);
            after = ProtectedSnapshot(after);
        }
        foreach (var field in fields)
            if (before[field] == null || !JsonNode.DeepEquals(before[field], after[field]))
                throw new InvalidOperationException($"Repository {field} changed. Refusing to proceed.");
    }

    public void AssertUnchanged(JsonObject baseline, bool fixer = false)
    {
        var current = Snapshot();
        Check(baseline, current, IdentityFields);
        if (!fixer) Check(baseline, current, "IndexFingerprint", "Fingerprint");
    }
}
