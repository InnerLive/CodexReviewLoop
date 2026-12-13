using System.Security.Cryptography;
using System.Text.Json.Nodes;
using Xunit;

namespace ReviewLoop.Tests;

public abstract class RepositoryFixture : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reviewloop-git-");
    private protected string Logs { get; }
    private protected Repository Repo { get; }

    protected RepositoryFixture()
    {
        Logs = root.CreateSubdirectory("runs/r1").FullName;
        var path = root.CreateSubdirectory("test repo").FullName;
        var git = new GitClient("git", ProcessRunner.CheckCommandLine);
        var init = git.Run(["init", "-q", "-b", "main", path]);
        Assert.True(init.ExitCode == 0, init.Stderr);
        Repo = new Repository(path);
        Git("config", "user.name", "Test User");
        Git("config", "user.email", "test@example.invalid");
        Git("config", "commit.gpgSign", "false");
        Git("config", "core.autocrlf", "false");
        Git("config", "core.hooksPath", Logs);
        Write("a.txt", "a");
        Write("b.txt", "b");
        Git("add", ".");
        Git("commit", "-qm", "base");
    }

    protected string Git(params string[] args) => Repo.Git(args);

    protected string FileAt(string path) => Path.Combine(Repo.Root, path);
    protected void Write(string path, string value)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(FileAt(path))!);
        File.WriteAllText(FileAt(path), value);
    }

    public void Dispose()
    {
        if (!root.Exists || !root.Name.StartsWith("reviewloop-git-", StringComparison.Ordinal) ||
            root.Parent!.FullName != Path.TrimEndingDirectorySeparator(Path.GetFullPath(Path.GetTempPath())))
            throw new InvalidOperationException("Unexpected test root.");
        if (OperatingSystem.IsWindows())
            foreach (var file in root.EnumerateFiles("*", SearchOption.AllDirectories)) file.IsReadOnly = false;
        root.Delete(true);
        GC.SuppressFinalize(this);
    }
}

public sealed class RepositoryTests : RepositoryFixture
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void BranchCreationReflogOutranksGraphAndCorrelatesCheckout(bool explicitSource)
    {
        Git("switch", "-q", "-c", "parent");
        Git("commit", "-qm", "parent", "--allow-empty");
        if (explicitSource)
        {
            Git("branch", "child", "parent");
            Git("switch", "-q", "child");
            Git("commit", "-qm", "child", "--allow-empty");
            Git("switch", "-q", "parent");
            Git("commit", "-qm", "parent later", "--allow-empty");
            Git("switch", "-q", "child");
        }
        else Git("switch", "-q", "-c", "child");
        var selector = new ReviewBase(new GitClient("git", ProcessRunner.CheckCommandLine), Repo.Root);
        Assert.Equal("parent", selector.FromReflog("child"));
        Assert.Equal("parent", Repo.AutomaticBase);
        Git("branch", "-D", "parent");
        Assert.Empty(selector.FromReflog("child"));
        Assert.Equal("main", Repo.AutomaticBase);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GraphGroupsTrackingRefAndFallsBackOnTiesOrIntegrationBranch(bool ambiguous)
    {
        Git("switch", "-q", "-c", "parent");
        Git("commit", "-qm", "parent", "--allow-empty");
        if (ambiguous) Git("branch", "second");
        else
        {
            Git("remote", "add", "origin", Repo.Root);
            Git("update-ref", "refs/remotes/origin/parent", Repo.Head);
            Git("branch", "--set-upstream-to", "origin/parent", "parent");
        }
        Git("switch", "-q", "-c", "child");
        Git("commit", "-qm", "child", "--allow-empty");
        Git("reflog", "expire", "--expire=all", "refs/heads/child");
        Assert.Equal(ambiguous ? "main" : "parent", Repo.AutomaticBase);
        Git("switch", "-q", "main");
        Git("merge", "--ff-only", "child");
        Assert.Equal("main", Repo.AutomaticBase);
    }

    [Fact]
    public void TransientGitQueryIsRetried()
    {
        Git("config", "alias.review-loop-flaky",
            "!if test -f .git/once; then echo recovered; else echo first >.git/once; exit 17; fi");
        Assert.Equal("recovered", Repo.Git("review-loop-flaky"));
    }

    [Fact]
    public void RejectsSubmoduleAndMissingSnapshotEvidenceWithoutMutatingIndex()
    {
        var before = Repo.Snapshot();
        foreach (var key in new[] { "Head", "IndexFingerprint", "Fingerprint", "Refs", "HeadRef", "Branch", "RefsFingerprint" })
        {
            var invalid = before.DeepClone().AsObject();
            invalid.Remove(key);
            Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(invalid));
        }
        Git("update-index", "--add", "--cacheinfo", "160000", Repo.Head, "dependency");
        Assert.Throws<InvalidDataException>(() => Repo.Backup(Logs));
        Assert.Equal("dependency", Git("diff", "--cached", "--name-only"));
    }

    [Fact]
    public void UntrackedSymlinkCannotRedirectBackupOutsideRepository()
    {
        var external = Path.Combine(Logs, "outside.txt");
        File.WriteAllText(external, "external");
        if (OperatingSystem.IsWindows())
        {
            // Directory junctions do not require the symlink privilege.
            var info = new System.Diagnostics.ProcessStartInfo("cmd.exe") { WorkingDirectory = Repo.Root };
            foreach (var arg in new[] { "/d", "/c", "mklink", "/J", "linked", Logs }) info.ArgumentList.Add(arg);
            using var proc = System.Diagnostics.Process.Start(info)!;
            proc.WaitForExit();
            Assert.Equal(0, proc.ExitCode);
        }
        else Directory.CreateSymbolicLink(FileAt("linked"), Logs);
        try
        {
            Assert.Throws<InvalidDataException>(() => Repo.Backup(Logs));
            Assert.Equal("external", File.ReadAllText(external));
        }
        finally { Directory.Delete(FileAt("linked")); }
    }

    [Fact]
    public void ExactRefInventoryAndFailureDeltaForBranchesTagsTechnicalRefsAndHead()
    {
        Git("symbolic-ref", "refs/remotes/demo/HEAD", "refs/heads/main");
        var current = Repo.Snapshot();
        Assert.Equal(Git("for-each-ref", "--format=%(refname) %(objectname) %(symref)"), string.Join('\n', current.Strings("Refs")));
        var rows = Git("for-each-ref", "--format=%(refname) %(objectname)").Split('\n').Order(StringComparer.InvariantCultureIgnoreCase);
        Assert.Equal(Checkpoint.Hash(string.Join('\n', rows)), current.Text("RefsFingerprint"));
        Repo.RecordRefFailure([], current, "unchanged", Logs);
        Assert.Empty(Directory.GetFiles(Logs));
        Write("a.txt", "preserved");
        JsonNode Capture(Action action)
        {
            var before = Repo.Snapshot();
            action();
            var state = new JsonObject { ["ActiveRoleCall"] = new JsonObject { ["Before"] = before } };
            Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(before, true));
            Repo.RecordRefFailure(state, before, "test", Logs);
            var proof = JsonNode.Parse(File.ReadAllBytes(state.Object("RefFailure").Text("Path")))!;
            Assert.True(JsonNode.DeepEquals(before["Refs"], proof.Object("Before")["Refs"]));
            Assert.True(JsonNode.DeepEquals(Repo.Snapshot()["Refs"], proof.Object("After")["Refs"]));
            Assert.Equal("preserved", File.ReadAllText(FileAt("a.txt")));
            return proof;
        }
        foreach (var name in new[] { "refs/heads/user", "refs/tags/user", "refs/codex/other" })
        {
            var proof = Capture(() => Git("update-ref", name, Repo.Head));
            Assert.Equal(["RefsFingerprint", "Refs"], proof.Strings("ChangedFields"));
            var delta = Assert.Single(proof.Array("RefDelta"));
            Assert.Equal("Added", delta.Text("Change"));
            Assert.Equal($"{name} {Repo.Head} ", delta.Text("Row"));
        }
        var symbolic = Capture(() => Git("symbolic-ref", "HEAD", "refs/heads/user"));
        Assert.Equal(["HeadRef"], symbolic.Strings("ChangedFields"));
        var move = Capture(() => Git("commit", "-qam", "move"));
        Assert.Contains("Head", move.Strings("ChangedFields"));
    }

    [Fact]
    public void ExclusiveLeaseAndReadOnlyProbe()
    {
        var path = FileAt(Git("rev-parse", "--git-path", "codex-review-loop.lock"));
        Assert.Equal("free", Repository.LeaseStatus(Repo.Root));
        Assert.Equal("missing", Repository.LeaseStatus(Repo.Root, distinguishMissing: true));
        Assert.Throws<InvalidOperationException>(() => Repo.Acquire(dryRun: true));
        Assert.False(File.Exists(path));
        using (var lease = Repo.Acquire())
        {
            Assert.Equal(0x80000001u, Repository.Lease.RequiredFlags);
            Assert.Equal(OperatingSystem.IsWindows(), lease.SystemAwake);
            Assert.Equal("held", Repository.LeaseStatus(Repo.Root));
            Assert.Throws<InvalidOperationException>(() => new Repository(Repo.Root).Acquire());
        }
        Assert.Equal("free", Repository.LeaseStatus(Repo.Root));
        using var probe = Repo.Acquire(dryRun: true);
        Assert.False(probe.SystemAwake);
        Assert.Equal("held", Repository.LeaseStatus(Repo.Root));
    }

    [Fact]
    public void FullCapturedInventoryIsValidatedBeforeOnlyTurnDiffRowsAreExcluded()
    {
        const string old = "refs/codex/turn-diffs/captures/old/base";
        Git("update-ref", old, Repo.Head);
        var snapshot = Repo.Snapshot();
        var inventory = Git("for-each-ref", "--format=%(refname) %(objectname) %(symref)").Split('\n');
        var rows = inventory.Select(row => string.Join(' ', row.Split(' ', 3).Take(2)));
        snapshot["Refs"] = Checkpoint.Node(inventory);
        snapshot["RefsFingerprint"] = Checkpoint.Hash(string.Join('\n', rows.Order(StringComparer.InvariantCultureIgnoreCase)));
        var captured = snapshot.ToJsonString();
        Git("update-ref", "-d", old);
        Git("update-ref", "refs/codex/turn-diffs/captures/new/base", Repo.Head);
        Repo.AssertUnchanged(snapshot);
        Assert.Equal(captured, snapshot.ToJsonString());

        var forged = snapshot.DeepClone().AsObject();
        forged["RefsFingerprint"] = new string('0', 64);
        Assert.Contains("fingerprint", Assert.Throws<InvalidDataException>(() => Repo.AssertUnchanged(forged)).Message);
        var modified = snapshot.DeepClone().AsObject();
        modified.Array("Refs")[System.Array.FindIndex(inventory, row => row.StartsWith(old, StringComparison.Ordinal))] =
            $"{old} {new string('0', Repo.Head.Length)} ";
        Assert.Contains("fingerprint", Assert.Throws<InvalidDataException>(() => Repo.AssertUnchanged(modified)).Message);
        var missing = snapshot.DeepClone().AsObject();
        missing.Remove("Refs");
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(missing));
        foreach (var name in new[] { "refs/tags/concurrent", "refs/codex/turn-diffs-other/base" })
        {
            Git("update-ref", name, Repo.Head);
            Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(snapshot));
            Git("update-ref", "-d", name);
        }
        Write("a.txt", "concurrent edit");
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(snapshot));
        Write("a.txt", "a");
        Write("new.txt", "unexpected");
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(snapshot));
        File.Delete(FileAt("new.txt"));
        Git("update-index", "--assume-unchanged", "a.txt");
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(snapshot));
    }

    [Fact]
    public void AnalysisRecoveryPreservesStagedContentEvenWhenWorktreeMatchesHead()
    {
        Write("a.txt", "staged intermediate content");
        Git("add", "a.txt");
        Write("a.txt", "a");
        Write("new.txt", "owned progress");
        var backup = Repo.Backup(Logs);
        var root = Path.GetDirectoryName(backup.Text("Manifest"))!;
        Assert.True(File.Exists(Path.Join(root, "files", "new.txt")));
        var manifest = Runs.Read(backup.Text("Manifest"));
        Assert.Equal(manifest.Text("IndexSha256"), Proof(Path.Join(root, "index")).Text("Sha256"));
        Write("new.txt", "reviewer mutation");
        Repo.Restore(backup);
        Repo.AssertUnchanged(backup.Object("Snapshot"));
        Assert.Equal("owned progress", File.ReadAllText(FileAt("new.txt")));
        Assert.Equal("a", File.ReadAllText(FileAt("a.txt")));
        Assert.Equal("staged intermediate content", Git("show", ":a.txt"));
    }

    [Fact]
    public void IndexAndByteEvidenceAreIndependentAndIncludeUntrackedPaths()
    {
        Git("config", "status.showUntrackedFiles", "no");
        var before = Repo.Snapshot();
        Write("untracked ü.txt", "unique");
        Assert.False(Repo.Clean);
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(before));
        Write("a.txt", "replacement");
        File.Delete(FileAt("b.txt"));
        File.WriteAllBytes(FileAt("binary"), [0xff, 0, 0x80]);
        var patch = Repo.Patch();
        Assert.Contains("unique", patch);
        Assert.Contains("GIT binary patch", patch);
        var original = Repo.Snapshot();
        Assert.Equal(["a.txt", "b.txt", "binary", "untracked ü.txt"], original.Strings("Paths"));
        Git("add", "-A");
        var staged = Repo.Snapshot();
        Assert.Equal(original.Text("Fingerprint"), staged.Text("Fingerprint"));
        Assert.NotEqual(original.Text("IndexFingerprint"), staged.Text("IndexFingerprint"));
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(original));
        File.WriteAllBytes(FileAt("binary"), [0x80, 0, 0xff]);
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(staged));
        Assert.NotEqual(staged.Text("Fingerprint"), Repo.Snapshot().Text("Fingerprint"));
    }

    [Fact]
    public void DetectsIndexFlagsAndSymbolicRetargetDespiteEqualObjectIds()
    {
        Git("branch", "other");
        Git("symbolic-ref", "refs/remotes/demo/HEAD", "refs/heads/main");
        var before = Repo.Snapshot();
        Git("update-index", "--assume-unchanged", "a.txt");
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(before));
        Git("update-index", "--no-assume-unchanged", "a.txt");
        Git("update-ref", "refs/codex/turn-diffs/1", Repo.Head);
        Repo.AssertUnchanged(before);
        Git("symbolic-ref", "refs/remotes/demo/HEAD", "refs/heads/other");
        var after = Repo.Snapshot();
        Assert.Equal(before.Text("RefsFingerprint"), after.Text("RefsFingerprint"));
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(before, fixer: true));
        Git("update-ref", "refs/codex/not-a-turn-diff", Repo.Head);
        Assert.Throws<InvalidOperationException>(() => Repo.AssertUnchanged(after, fixer: true));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AnalysisRecoveryRestoresBranchRefsIndexFlagsStagedSplitAndFiles(bool detached)
    {
        if (detached) Git("checkout", "--detach", "-q");
        Write("a.txt", "stage one");
        Git("add", "a.txt");
        Write("a.txt", "stage two");
        File.Delete(FileAt("b.txt"));
        Write("nested/new.txt", "new");
        File.WriteAllBytes(FileAt("bin"), [0, 0xff]);
        var backup = Repo.Backup(Logs);
        Git("checkout", "-qb", "temporary");
        Write("a.txt", "analysis");
        Write("b.txt", "analysis");
        Write("bin", "analysis");
        Write("extra", "leftover");
        File.Delete(FileAt("nested/new.txt"));
        Git("add", "-A");
        Git("commit", "-qm", "unexpected");
        Git("tag", "temporary-tag");
        Git("update-index", "--skip-worktree", "a.txt");
        Write("untracked", "analysis");
        Repo.Restore(backup);
        Repo.Restore(backup);
        Repo.AssertUnchanged(backup.Object("Snapshot"));
        Assert.Equal("stage one", Git("show", ":a.txt"));
        Assert.Equal("stage two", File.ReadAllText(FileAt("a.txt")));
        Assert.False(File.Exists(FileAt("b.txt")));
        Assert.False(File.Exists(FileAt("untracked")));
        Assert.Equal("new", File.ReadAllText(FileAt("nested/new.txt")));
        Assert.Equal(new byte[] { 0, 0xff }, File.ReadAllBytes(FileAt("bin")));
        Assert.Equal(detached ? "" : "main", Repo.Branch);
    }

    [Theory]
    [InlineData("manifest.json")]
    [InlineData("index")]
    [InlineData("files/a.txt")]
    public void CorruptBackupNeverStartsCleanup(string artifact)
    {
        Write("a.txt", "fixer");
        var backup = Repo.Backup(Logs);
        Write("a.txt", "interrupted");
        Write("new", "analysis");
        Git("tag", "unexpected");
        var current = Repo.Snapshot();
        File.AppendAllText(Path.Combine(Path.GetDirectoryName(backup.Text("Manifest"))!, artifact), "tampered");
        Assert.Throws<InvalidDataException>(() => Repo.Restore(backup));
        Repo.AssertUnchanged(current);
    }

    static JsonObject Proof(string path) => new()
    {
        ["Path"] = path,
        ["Sha256"] = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)))
    };

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExternalRefChangeRequiresBoundEvidenceAndAnExactUnchangedCandidate(bool intervening)
    {
        var statePath = Path.Combine(Logs, "state.json");
        var evidencePath = Path.Combine(Logs, "approval.json");
        var ledger = Path.Combine(Path.GetDirectoryName(Logs)!, "ledger-v2.json");
        var actor = Path.Combine(Logs, "actor.log");
        var role = Path.Combine(Logs, "role.log");
        File.WriteAllText(ledger, "{}");
        File.WriteAllText(actor, "operator evidence");
        File.WriteAllText(role, "role transcript");
        var before = Repo.Snapshot();
        var state = new JsonObject
        {
            ["RunRoot"] = Logs,
            ["RunId"] = "run",
            ["RepoPath"] = Repo.Root,
            ["Status"] = "failed",
            ["CurrentHead"] = Repo.Head,
            ["Branch"] = Repo.Branch,
            ["ReviewBase"] = "main",
            ["ReviewBaseCommit"] = Repo.Head,
            ["ActiveRoleCall"] = new JsonObject { ["Role"] = "Fixer", ["Before"] = before }
        };
        Write("a.txt", "partial candidate");
        Git("tag", "external");
        Repo.RecordRefFailure(state, before, "call", Logs);
        Checkpoint.Write(statePath, state);
        var failure = state.Object("RefFailure");
        var proof = JsonNode.Parse(File.ReadAllBytes(failure.Text("Path")))!;
        var evidence = new JsonObject
        {
            ["SchemaVersion"] = "1.0",
            ["OperatorApproved"] = true,
            ["RepoPath"] = Repo.Root,
            ["Failure"] = failure.DeepClone(),
            ["RunId"] = "run",
            ["CallId"] = "call",
            ["ReviewBaseCommit"] = Repo.Head,
            ["Ledger"] = Proof(ledger),
            ["ExternalActorEvidence"] = new JsonArray(Proof(actor)),
            ["RoleEvidence"] = new JsonArray(Proof(role)),
            ["ApprovedRefDelta"] = proof.Array("RefDelta").DeepClone()
        };
        JsonObject Check(bool dry = false)
        {
            Checkpoint.Write(evidencePath, evidence);
            return Repo.Requalify(state, statePath, evidencePath, dry);
        }
        var preview = Check(true);
        Assert.Equal("requalification_ready", preview.Text("Status"));
        Assert.False(preview.Flag("CandidateApproved"));
        Assert.Throws<InvalidDataException>(() => Check());
        evidence["StateSha256"] = preview.Text("StateSha256");
        evidence["Candidate"] = preview.Object("Candidate").DeepClone();
        evidence["OperatorApproved"] = false;
        Assert.Throws<InvalidDataException>(() => Check());
        evidence["OperatorApproved"] = true;
        evidence["ApprovedRefDelta"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => Check());
        evidence["ApprovedRefDelta"] = proof.Array("RefDelta").DeepClone();
        evidence["RoleEvidence"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => Check());
        evidence["RoleEvidence"] = new JsonArray(Proof(role));
        evidence["ExternalActorEvidence"] = new JsonArray();
        Assert.Throws<InvalidDataException>(() => Check());
        evidence["ExternalActorEvidence"] = new JsonArray(Proof(actor));
        File.AppendAllText(actor, "changed");
        Assert.Throws<InvalidDataException>(() => Check());
        File.WriteAllText(actor, "operator evidence");
        Git("tag", "additional");
        Assert.Throws<InvalidDataException>(() => Check());
        if (intervening)
        {
            var otherActor = Path.Combine(Logs, "intervening.log");
            File.WriteAllText(otherActor, "separate actor");
            var later = Repo.Snapshot();
            var row = later.Strings("Refs").Single(r => r.StartsWith("refs/tags/additional ", StringComparison.Ordinal));
            evidence["ApprovedInterveningRefDelta"] = Checkpoint.Node(new[] { new { Change = "Added", Row = row } });
            evidence["Candidate"] = later;
            Assert.Throws<InvalidDataException>(() => Check());
            evidence["InterveningActorEvidence"] = new JsonArray(Proof(otherActor));
            Assert.True(Check(true).Flag("CandidateApproved"));
            File.AppendAllText(otherActor, "changed");
            Assert.Throws<InvalidDataException>(() => Check());
            File.WriteAllText(otherActor, "separate actor");
            Git("branch", "unapproved");
            Assert.Throws<InvalidDataException>(() => Check());
            Git("branch", "-D", "unapproved");
        }
        else Git("tag", "-d", "additional");
        Git("update-ref", "refs/codex/additional", Repo.Head);
        Assert.Throws<InvalidDataException>(() => Check());
        Git("update-ref", "-d", "refs/codex/additional");
        Git("checkout", "--detach", "-q");
        Assert.Throws<InvalidOperationException>(() => Check());
        Git("checkout", "-q", "main");
        Write("a.txt", "different");
        Assert.Throws<InvalidOperationException>(() => Check());
        Write("a.txt", "partial candidate");
        Git("add", "a.txt");
        Assert.Throws<InvalidOperationException>(() => Check());
        Git("restore", "--staged", "a.txt");
        Assert.True(JsonNode.DeepEquals(state, JsonNode.Parse(File.ReadAllBytes(statePath))));
        // Simulate process death after the durable receipt and before saving state.
        Assert.Equal("requalified", Check().Text("Status"));
        state = JsonNode.Parse(File.ReadAllBytes(statePath))!.AsObject();
        var applied = Check();
        Assert.Equal("requalified", applied.Text("Status"));
        Assert.False(applied.Flag("QualificationClaim"));
        Assert.Null(state["RefFailure"]);
        Repo.AssertUnchanged(state.Object("RequalifiedCandidate"));
        state["Stage"] = "review_round_requested";
        state["ActiveRoleCall"] = null;
        Checkpoint.Write(statePath, state);
        state = JsonNode.Parse(File.ReadAllBytes(statePath))!.AsObject();
        Assert.Equal("already_requalified", Check().Text("Status"));
        File.AppendAllText(ledger, "different");
        Assert.Throws<InvalidDataException>(() => Check());
    }
}
