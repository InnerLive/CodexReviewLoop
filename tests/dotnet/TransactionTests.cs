using System.Text.Json.Nodes;
using Xunit;

namespace ReviewLoop.Tests;

public sealed class TransactionTests : RepositoryFixture
{
    [Fact]
    public void AssessmentSeesStagedAndUntrackedFilesAfterSafeNormalization()
    {
        var before = Repo.Snapshot();
        Write("a.txt", "tracked change");
        Write("new[1].txt", "newly staged change");
        File.Delete(FileAt("b.txt"));
        Git("add", "-A");
        Write("new.txt", "untracked change");
        var staged = Repo.Snapshot();
        Assert.Contains("tracked change", Repo.Patch());
        Assert.Contains("new.txt", Repo.Patch());
        Assert.Contains("untracked change", Repo.Patch());
        Repo.NormalizeFixerIndex(before);
        var after = Repo.Snapshot();
        Assert.Equal(staged.Text("Fingerprint"), after.Text("Fingerprint"));
        Assert.Equal(before.Text("IndexFingerprint"), after.Text("IndexFingerprint"));
        Assert.Contains("newly staged change", Repo.Patch());
        Assert.Contains("untracked change", Repo.Patch());
    }

    JsonObject Pending(string message = "verified change") => new()
    {
        ["Before"] = Repo.Snapshot(),
        ["Message"] = message
    };

    [Fact]
    public void NormalizationKeepsExplicitlyStagedIgnoredFilesVisible()
    {
        var before = Repo.Snapshot();
        Write(".gitignore", "excluded\n");
        Write("excluded", "candidate");
        Git("add", "-f", "excluded");
        var staged = Repo.Snapshot();
        Assert.Throws<InvalidOperationException>(() => Repo.NormalizeFixerIndex(before));
        Repo.AssertUnchanged(staged);
    }

    [Fact]
    public void CommitStagesOnlyVerifiedLiteralPathsAndReplaysExactlyOnce()
    {
        var parent = Repo.Head;
        var message = "Überprüft ✅\n\n" + string.Concat(Enumerable.Repeat("中文 👩‍💻\n", 6000)) + "last";
        Write("a.txt", "patched");
        Write("[abc] file", "untracked");
        Write("-option", "literal");
        Write("nested/new ü.txt", "new");
        File.Delete(FileAt("b.txt"));
        var pending = Pending(message);
        var saved = new List<JsonObject>();
        void Save() => saved.Add(pending.DeepClone().AsObject());
        var next = Repo.Commit(pending, Save, seal: advance =>
        {
            Assert.Equal(2, saved.Count);
            Assert.Equal(parent, Repo.Head);
            advance();
        });
        Assert.NotEqual(parent, next);
        Assert.True(Repo.Clean);
        Assert.Null(saved[0]["Commit"]);
        Assert.Equal(next, saved[1].Text("Commit"));
        Assert.Equal(saved[0].Text("Tree"), Git("rev-parse", "HEAD^{tree}"));
        Assert.Equal(message, Git("show", "-s", "--format=%B", "HEAD"));
        Assert.Equal("literal", Git("show", "HEAD:-option"));
        Assert.Equal("untracked", Git("show", "HEAD:[abc] file"));
        Assert.Equal("new", Git("show", "HEAD:nested/new ü.txt"));
        Assert.Equal(parent, Git("rev-parse", "HEAD^"));
        var replay = saved[1];
        replay["Message"] = "decoder differed";
        Assert.Equal(next, Repo.Commit(replay, () => throw new Exception("unexpected save")));
        Write("intervening", "human");
        var ex = Assert.Throws<InvalidOperationException>(() => Repo.Commit(replay, () => { }));
        Assert.Contains("intervening", ex.Message);
    }

    [Fact]
    public void SealedCommitCanResumeBeforeHeadAdvance()
    {
        Write("a.txt", "fix");
        var pending = Pending();
        var parent = Repo.Head;
        Assert.Throws<OperationCanceledException>(() =>
            Repo.Commit(pending, () => { }, seal: _ => throw new OperationCanceledException()));
        Assert.Equal(parent, Repo.Head);
        Assert.NotNull(pending["Commit"]);
        Assert.Equal(pending.Text("Commit"), Repo.Commit(pending, () => throw new Exception("unexpected save")));
        Git("tag", "concurrent");
        Assert.Throws<InvalidOperationException>(() => Repo.Commit(pending, () => { }));
        Git("tag", "-d", "concurrent");
        Git("update-index", "--skip-worktree", "a.txt");
        Assert.Throws<InvalidOperationException>(() => Repo.Commit(pending, () => { }));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AutoCommitOffLeavesOneRecoverableSealedTree(bool manuallyCommit)
    {
        Write("a.txt", "fix");
        var pending = Pending("accepted\n\nmulti-line");
        var parent = Repo.Head;
        Assert.Throws<InvalidOperationException>(() => Repo.Commit(pending, () => { }, false));
        Assert.Equal(parent, Repo.Head);
        Assert.Equal(Git("write-tree"), pending.Text("Tree"));
        Assert.Null(pending["Commit"]);
        if (manuallyCommit) Git("commit", "-qm", pending.Text("Message"));
        var head = Repo.Commit(pending, () => { });
        Assert.Equal(head, Repo.Head);
        Assert.NotEqual(parent, head);
        Assert.True(Repo.Clean);
    }

    [Fact]
    public void ReassessmentUnstagesExactTreeOnlyAndLeavesPartialIndexUntouched()
    {
        Write("a.txt", "fix");
        Write("added", "addition");
        var pending = Pending();
        Assert.Throws<InvalidOperationException>(() => Repo.Commit(pending, () => { }, false));
        Repo.Unstage(pending);
        Repo.Unstage(pending);
        Repo.AssertUnchanged(pending.Object("Before"));
        Git("add", "a.txt");
        Write("a.txt", "unstaged");
        var partial = Pending();
        Assert.Throws<InvalidOperationException>(() => Repo.NormalizeFixerIndex());
        Assert.Throws<InvalidOperationException>(() => Repo.Unstage(partial));
        Assert.Throws<InvalidOperationException>(() => Repo.Commit(partial, () => { }));
        Repo.AssertUnchanged(partial.Object("Before"));
        Assert.Equal("fix", Git("show", ":a.txt"));
        Assert.Equal("unstaged", File.ReadAllText(FileAt("a.txt")));
    }

    [Theory]
    [InlineData("before")]
    [InlineData("index")]
    [InlineData("worktree")]
    [InlineData("branch")]
    [InlineData("ref")]
    [InlineData("competing commit")]
    public void ConcurrentChangesNeverEnterTheVerifiedCommit(string phase)
    {
        var parent = Repo.Head;
        Write("a.txt", "fix");
        var pending = Pending();
        if (phase == "before") Write("user file", "unrelated");
        Assert.Throws<InvalidOperationException>(() => Repo.Commit(pending, () => { }, seal: advance =>
        {
            switch (phase)
            {
                case "index": Git("restore", "--staged", "a.txt"); break;
                case "worktree": Write("a.txt", "other change"); break;
                case "branch": Git("checkout", "-qb", "other"); break;
                case "ref": Git("tag", "other"); break;
                case "competing commit": Git("commit", "-qm", "unrelated"); break;
                default: Assert.Fail("Unrelated work must be rejected before staging."); break;
            }
            advance();
        }));
        if (phase == "competing commit")
        {
            Assert.NotEqual(parent, Repo.Head);
            Assert.Throws<InvalidOperationException>(() => Repo.Commit(pending, () => { }));
            Assert.Equal("unrelated", Git("show", "-s", "--format=%B", "HEAD"));
        }
        else Assert.Equal(parent, Repo.Head);
        if (phase == "before")
        {
            Assert.Equal("", Git("diff", "--cached", "--name-only"));
            Assert.Equal("unrelated", File.ReadAllText(FileAt("user file")));
        }
    }

    [Fact]
    public void NoOpNeverCreatesACommit()
    {
        var parent = Repo.Head;
        Assert.Equal(parent, Repo.Commit(Pending(), () => throw new Exception("unexpected save")));
        Assert.Equal(parent, Repo.Head);
    }
}

public sealed class TransactionGateTests : RepositoryFixture
{
    readonly JsonObject recovery = [];
    static readonly string[] Args = ["restore", "--worktree", "--", "a.txt"];
    const string TestName = "Targeted regression test";

    [Fact]
    public void PreflightKeepsSymbolicCommands()
    {
        HostGate[] gates = [
            new("Solution tests", "dotnet", ["test", "Project.sln"], ChangePolicy.Fail),
            new("Git diff check", "git", ["diff", "--check"], ChangePolicy.Fail)
        ];
        GateRunner.Preflight(Repo, gates);
        Assert.Equal(["dotnet", "git"], gates.Select(g => g.FilePath));
    }

    [Fact]
    public void MissingExecutableFailsPreflightAndTargetedTestReturnsLaunchError()
    {
        const string missing = "review-loop-command-that-does-not-exist";
        var gate = new HostGate("Missing gate", missing, [], ChangePolicy.Fail);
        Assert.Throws<InvalidOperationException>(() => GateRunner.Preflight(Repo, [gate]));
        Assert.Equal(-1, GateRunner.Run(Repo, recovery, () => { }, Logs, missing, [], "Fail", [], 10, default, name: TestName));
        Assert.Empty(recovery);
    }

    [Fact]
    public void InvalidLaunchIsDetectedBeforeAnyGateCheckpoint()
    {
        var path = Path.Join(Logs, OperatingSystem.IsWindows() ? "gate.cmd" : "gate");
        File.WriteAllText(path, "");
        var gate = new HostGate("Cannot launch", path, ["a&b"], ChangePolicy.Fail);
        Assert.Throws<InvalidOperationException>(() => GateRunner.Preflight(Repo, [gate]));
        var exit = GateRunner.Run(Repo, recovery, () => throw new Exception("unexpected checkpoint"),
            Logs, path, gate.Arguments, "Fail", [], 10, default, name: TestName);
        Assert.Equal(-1, exit);
        Assert.Empty(recovery);
    }

    [Theory]
    [InlineData("Host gate", "RestoreMatching")]
    [InlineData(TestName, "RestoreAll")]
    public void RunsActualCommandPreservesMutationByDefaultAndResumesWithUpdatedPolicy(string name, string mode)
    {
        Write("a.txt", "verified");
        var before = Repo.Snapshot();
        var checkpoints = new List<JsonObject>();
        void Save() => checkpoints.Add(recovery.DeepClone().AsObject());
        var ex = Assert.Throws<InvalidOperationException>(() =>
            GateRunner.Run(Repo, recovery, Save, Logs, "git", Args, "Fail", [], 10, default, name: name));
        Assert.Contains("a.txt", ex.Message);
        Assert.Contains("RestoreAll", ex.Message);
        Assert.Equal(2, checkpoints.Count);
        Assert.Null(checkpoints[0]["Observed"]);
        Assert.NotNull(checkpoints[1]["Observed"]);
        Assert.Equal("a", File.ReadAllText(FileAt("a.txt")));
        Assert.Throws<InvalidOperationException>(() => GateRunner.Recover(Repo, recovery, Save, "git", ["status"], mode, [], name));
        var observed = false;
        int exitCode = GateRunner.Run(Repo, recovery, Save, Logs, "git", Args, mode,
            mode == "RestoreMatching" ? ["^a[.]txt$"] : [], 10, default, name: name,
            observe: (result, stdout) =>
            {
                Assert.True(File.Exists(stdout));
                Assert.Equal(0, result.ExitCode);
                observed = true;
            });
        Assert.Equal(0, exitCode);
        Assert.True(observed);
        Assert.Empty(recovery);
        Repo.AssertUnchanged(before);
    }

    JsonObject StartRecovery()
    {
        Write("a.txt", "verified");
        Write("cache/delete", "baseline");
        Write("cache/modify", "another");
        Write("untouched", "untouched");
        recovery["Name"] = "Host gate";
        recovery["Executable"] = "git";
        recovery["Arguments"] = Checkpoint.Node(Args);
        recovery["Backup"] = Repo.Backup(Logs);
        Write("a.txt", "gate");
        File.Delete(FileAt("b.txt"));
        File.Delete(FileAt("cache/delete"));
        Write("cache/modify", "gate");
        Write("cache/new", "gate");
        return recovery.Object("Backup");
    }

    void Recover(string mode = "RestoreAll", params string[] patterns) =>
        GateRunner.Recover(Repo, recovery, () => { }, "git", Args, mode, patterns);

    [Fact]
    public void MixedMutationPreservesEverythingAndRestoresIdempotentlyAfterInterruption()
    {
        var backup = StartRecovery();
        var stamp = File.GetLastWriteTimeUtc(FileAt("untouched"));
        var observed = Repo.Snapshot();
        Assert.Throws<InvalidOperationException>(() => Recover("RestoreMatching", "^cache/"));
        Repo.AssertUnchanged(observed);
        File.Delete(FileAt("cache/new"));
        Recover();
        Recover();
        Repo.AssertUnchanged(backup.Object("Snapshot"));
        Assert.Equal(stamp, File.GetLastWriteTimeUtc(FileAt("untouched")));
        Assert.Equal("b", File.ReadAllText(FileAt("b.txt")));
        Assert.Equal("baseline", File.ReadAllText(FileAt("cache/delete")));
    }

    [Theory]
    [InlineData("new")]
    [InlineData("modified")]
    [InlineData("corrupt backup")]
    public void NoAutomaticCleanupAfterInterveningChange(string change)
    {
        var backup = StartRecovery();
        Assert.Throws<InvalidOperationException>(() => Recover("Fail"));
        if (change == "corrupt backup") File.AppendAllText(backup.Text("Manifest"), "changed");
        else Write(change == "new" ? "unrelated" : "a.txt", "operator edit");
        var current = Repo.Snapshot();
        if (change == "corrupt backup") Assert.Throws<InvalidDataException>(() => Recover());
        else Assert.Throws<InvalidOperationException>(() => Recover());
        Repo.AssertUnchanged(current);
        Assert.NotEmpty(recovery);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void EvenRestoreAllPreservesIndexAndRefViolations(bool stage)
    {
        StartRecovery();
        if (stage) Git("add", "a.txt");
        else Git("tag", "unexpected");
        var observed = Repo.Snapshot();
        Assert.Throws<InvalidOperationException>(() => Recover());
        Assert.NotNull(recovery["Observed"]);
        Repo.AssertUnchanged(observed);
    }

    [Fact]
    public void TargetedTestAcceptsStructuredArgumentsAndPersistsLogs()
    {
        var transcript = "";
        var code = GateRunner.Run(Repo, recovery, () => { }, Logs, "git",
            ["show", "-s", "--format=format:argument with spaces & literal ; tokens"], "Fail", [], 10,
            default, name: TestName, observe: (_, stdout) => transcript = File.ReadAllText(stdout));
        Assert.Equal(0, code);
        Assert.Contains("argument with spaces & literal ; tokens", transcript);
        Assert.Empty(recovery);
    }
}
