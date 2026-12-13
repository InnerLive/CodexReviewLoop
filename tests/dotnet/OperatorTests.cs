using System.Text.Json;
using System.Text.Json.Nodes;
using Xunit;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop.Tests;

public sealed class OperatorTests : IDisposable
{
    readonly string? oldHome = Environment.GetEnvironmentVariable("REVIEWLOOP_HOME");
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reviewloop-operator-");
    readonly JsonObject state;
    readonly Operator op;
    string Repo => Path.Join(root.FullName, "repo");
    string RunRoot => Path.Join(root.FullName, "runs", "test-run");
    string FileName => Path.Join(RunRoot, "run-v1.json");
    string Log => Path.Join(RunRoot, "terminal.log");
    string Id => Runs.Id(FileName);
    Run Current => Runs.Get(Id);

    public OperatorTests()
    {
        Directory.CreateDirectory(RunRoot);
        Directory.CreateDirectory(Repo);
        var git = new GitClient("git", _ => { });
        var result = git.Run(["-C", Repo, "init", "-q", "-b", "main"]);
        Assert.True(result.ExitCode == 0, result.Stderr);
        Environment.SetEnvironmentVariable("REVIEWLOOP_HOME", Path.Join(root.FullName, "home"));
        Directory.CreateDirectory(Runs.Index);
        state = Node(new
        {
            Format = "reviewloop-dotnet-1",
            RunId = Path.GetFileName(RunRoot),
            RunRoot,
            RepoPath = Repo,
            Branch = "main",
            ReviewBase = "HEAD",
            ReviewBaseCommit = "base",
            CreatedAt = Stamp,
            UpdatedAt = Stamp,
            CurrentHead = "head",
            Status = "running",
            Stage = "initialized",
            ReviewCycle = 0,
            CleanPasses = 0,
            ReviewCyclesThisInvocation = 0,
            ActiveFindingIds = Array.Empty<string>(),
            ActiveWorkIds = Array.Empty<string>(),
            Operator = new { Version = 1, Revisions = new { Architect = 0, Fixer = 0, Reviewer = 0 }, Requests = Array.Empty<string>() }
        }).AsObject();
        op = new Operator(state);
        Save();
        Register(FileName);
    }

    void Register(string path) => Write(Path.Join(Runs.Index, Runs.Id(path) + ".json"),
        Node(new Registration(path, ["--repo", Repo], int.MaxValue, 0)));
    void Save() => Write(FileName, state);
    public void Dispose()
    {
        Environment.SetEnvironmentVariable("REVIEWLOOP_HOME", oldHome);
        Fixture.DeleteTemporaryRoot(root);
    }

    string Send(Intervention command, bool user = true) => Operator.Publish(Current, command, user, false);
    string FileFor(string id) => Path.Join(op.Mailbox, id + ".json");
    JsonObject Status(string? since = null) => Operator.ReadStatus(Current, since);
    void Import()
    {
        using var guard = op.Lock();
        op.Import();
        Save();
    }

    [Fact]
    public void StatusReadsSavedFactsWithoutMutatingGitOrCreatingMailbox()
    {
        var before = File.ReadAllBytes(FileName);
        var git = new GitClient("git", _ => { });
        string GitStatus() => git.Run(["-C", Repo, "status", "--porcelain"]).Stdout;
        var original = GitStatus();
        var report = Status();
        var saved = report.Object("Saved");
        var observed = report.Object("Observed");
        Assert.Equal("test-run", saved["Run"].Text("RunId"));
        Assert.Equal(0, saved.Number("ReviewCyclesThisInvocation"));
        Assert.Equal("head", saved.Text("CurrentHead"));
        Assert.Equal("initialized", saved.Text("Phase"));
        Assert.Equal("checkpoint UpdatedAt", observed["LastActivity"].Text("Source"));
        Assert.True((double)observed["LastActivity"]!["AgeSeconds"]! >= 0);
        Assert.Null(observed["RepositoryLease"]);
        Assert.Null(observed["Process"]);
        Assert.Null(saved["MaxReviewCycles"]);
        Assert.Null(saved["Work"]);
        Assert.Null(saved["ModelTier"]);
        Assert.Null(report["Changes"]);
        Assert.Empty(report.Array("Requests"));
        Assert.False(Directory.Exists(op.Mailbox));
        Assert.Equal(before, File.ReadAllBytes(FileName));
        Assert.Equal(original, GitStatus());
    }

    [Fact]
    public void SavedRoleAndLeaseAreIndependentOfInvocationAndProcessEvidence()
    {
        state.Remove("ReviewCyclesThisInvocation");
        state["ReviewCycle"] = 7;
        state["ActiveRoleCall"] = Node(new { Role = "Fixer", CallId = "saved-call" });
        Save();
        var repo = new Repository(Repo);
        using (repo.Acquire())
        {
            var report = Status();
            var saved = report.Object("Saved");
            Assert.Equal(7, saved.Number("ReviewCycle"));
            Assert.Null(saved["ReviewCyclesThisInvocation"]);
            Assert.Equal("saved-call", saved["ActiveRole"].Text("CallId"));
            Assert.Null(saved["ActiveRole"]!["StartedAt"]);
            Assert.Null(report["Observed"]!["ProcessId"]);
            Assert.Equal("held", report["Observed"].Text("RepositoryLease"));
        }
        Assert.Equal("free", Status()["Observed"].Text("RepositoryLease"));
        state["RepoPath"] = Path.Join(root.FullName, "missing");
        Save();
        var unavailable = Status();
        Assert.Null(unavailable["Observed"]!["RepositoryLease"]);
        Assert.Equal("initialized", unavailable["Saved"].Text("Phase"));
    }

    [Fact]
    public void PendingStatusMergesMailboxAndCheckpointWithoutRedelivery()
    {
        var first = Send(new("message", "FIRST", "Fixer,Architect"));
        var finished = Send(new("message", "FINISHED", "Architect"));
        Import();
        op.Deliver("Architect", "a", [first, finished]);
        Save();
        var reassess = Send(new("reassess", "counter-evidence"));
        var pause = Send(new("pause", "Handover", "BeforeCommit"));
        var critic = Send(new("critic", "Repeated failures"));
        var before = File.ReadAllBytes(FileName);
        var requests = Status().Rows("Requests").ToDictionary(r => r.Text("Id"));
        Assert.Equal(4, requests.Count);
        Assert.Equal("checkpoint", requests[first].Text("Source"));
        Assert.Equal(["Fixer"], requests[first].Strings("PendingTo"));
        Assert.False(requests.ContainsKey(finished));
        foreach (var id in new[] { reassess, pause, critic })
        {
            Assert.Equal("mailbox", requests[id].Text("Source"));
            Assert.Equal("published", requests[id].Text("Status"));
        }
        Assert.Equal("BeforeCommit", requests[pause].Text("PauseAt"));
        Assert.Equal(before, File.ReadAllBytes(FileName));
        Import();
        Assert.Empty(op.Due("Architect", "orientation"));
        Assert.True(op.Reassessment);
        Assert.True(op.Required("Architect"));
        Assert.Equal(reassess, Assert.Single(op.Due("Architect", "advice")).Text("Id"));
        op.Deliver("Architect", "advice", [reassess]);
        op.Deliver("Fixer", "fix", [first]);
        Import();
        Assert.Empty(op.Due("Architect"));
        Assert.Empty(op.Due("Fixer"));
        Assert.False(op.Reassessment);
        Assert.Equal(2, Status().Array("Requests").Count);
    }

    [Fact]
    public void CompleteUnicodeLinesArePagedWithoutReplayingPartialRecords()
    {
        File.WriteAllText(Log, "initial\n");
        var start = Status();
        Assert.Equal("terminal.log LastWriteTimeUtc", start["Observed"]!["LastActivity"].Text("Source"));
        File.AppendAllText(Log, string.Concat(Enumerable.Range(1, 52).Select(n => $"Zeile {n} äö 漢字\n")) + "partial ä");
        var first = Status(start.Text("Cursor"));
        var lines = first.Object("Changes").Strings("Lines");
        Assert.Equal(50, lines.Length);
        Assert.Equal("Zeile 1 äö 漢字", lines[0]);
        Assert.Equal("Zeile 50 äö 漢字", lines[^1]);
        Assert.True(first["Changes"].Flag("HasMore"));
        var second = Status(first.Text("Cursor"));
        Assert.Equal(["Zeile 51 äö 漢字", "Zeile 52 äö 漢字"], second.Object("Changes").Strings("Lines"));
        Assert.False(second["Changes"].Flag("HasMore"));
        Assert.Empty(Status(second.Text("Cursor")).Object("Changes").Strings("Lines"));
        File.AppendAllText(Log, " done\n");
        Assert.Equal(["partial ä done"], Status(second.Text("Cursor")).Object("Changes").Strings("Lines"));
    }

    [Fact]
    public void RejectsMalformedForeignAndResetCursors()
    {
        File.WriteAllText(Log, "first\n");
        var cursor = Status().Text("Cursor");
        Assert.Throws<InvalidDataException>(() => Status("broken"));
        var saved = JsonNode.Parse(Convert.FromBase64String(cursor))!.AsObject();
        saved["Run"] = "another run";
        var foreign = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(saved));
        Assert.Contains("different run", Assert.Throws<InvalidDataException>(() => Status(foreign)).Message);
        foreach (var content in new[] { "other\n", "" })
        {
            File.WriteAllText(Log, content);
            Assert.Contains("reset or replaced", Assert.Throws<InvalidDataException>(() => Status(cursor)).Message);
        }
    }

    [Fact]
    public void StatusAndMonitorRedactAndBoundContextWithoutChangingArtifacts()
    {
        const string secret = "example-credential-1234567890";
        var start = Status();
        var text = $"password={secret}\n" + string.Concat(Enumerable.Repeat("evidence ", 80));
        var id = Send(new("message", text, "Architect"));
        File.WriteAllText(Log, $"\u001b[32mpassword={secret}\u001b[0m\n");
        var before = File.ReadAllBytes(Log);
        var status = Status(start.Text("Cursor"));
        var request = Assert.Single(status.Rows("Requests"));
        Assert.Equal(240, request.Text("Message").Length);
        Assert.Equal(["Architect"], request.Strings("To"));
        Assert.DoesNotContain(secret, status.ToJsonString());
        Assert.DoesNotContain('\u001b', Assert.Single(status.Object("Changes").Strings("Lines")));
        Assert.Contains("[redacted]", Assert.Single(status.Object("Changes").Strings("Lines")));
        Assert.Equal(before, File.ReadAllBytes(Log));
        Assert.Equal(text, Runs.Read(FileFor(id)).Text("Message"));
        Import();
        Assert.Equal(request.Text("Message"), Assert.Single(Status().Rows("Requests")).Text("Message"));
        Assert.Equal(text, Assert.Single(op.Due("Architect")).Text("Message"));
        Assert.DoesNotContain('\n', Operator.Summary(text));
    }

    [Fact]
    public void StatusOnlyPublishesCompactCandidateAndCommitFacts()
    {
        state["RetainedCandidate"] = Node(new
        {
            ClusterId = "candidate",
            Attempt = 2,
            Snapshot = new { Head = "head", Fingerprint = "tree", Untracked = "PRIVATE" },
            Artifact = "PRIVATE"
        });
        state["PendingCommit"] = Node(new { PreHead = "head", ExpectedCommit = "commit", Verification = "PRIVATE" });
        state["PartialFixRecovery"] = Node(new { Details = "PRIVATE" });
        state["ActiveFindingIds"] = Node(new[] { "finding" });
        state["ActiveWorkIds"] = Node(new[] { "work" });
        Save();
        var status = Status();
        var work = status.Object("Saved").Object("Work");
        Assert.Equal("head", work["RetainedCandidate"]!["Snapshot"].Text("Head"));
        Assert.Equal("commit", work["PendingCommit"].Text("ExpectedCommit"));
        Assert.Equal(["finding"], work.Strings("ActiveFindingIds"));
        Assert.Equal(["work"], work.Strings("ActiveWorkIds"));
        Assert.Contains("PartialFixRecovery", work.Strings("Recovery"));
        Assert.DoesNotContain("PRIVATE", status.ToJsonString());
    }

    [Fact]
    public void RegistrationsRejectCopiedStateAndLeaveOtherRunsAvailable()
    {
        var report = Status();
        Assert.Equal("initialized", report["Saved"].Text("Phase"));
        var copied = Directory.CreateDirectory(Path.Join(root.FullName, "copied"));
        var other = Path.Join(copied.FullName, "run-v1.json");
        File.Copy(FileName, other);
        Register(other);
        Assert.Throws<InvalidDataException>(() => Runs.Get(Runs.Id(other)));
        Assert.Single(Runs.List());
    }

    [Fact]
    public void MailboxMustRemainOutsideRepositoryAndAliasesShareTheirCursor()
    {
        var old = Runs.Home;
        var before = Status();
        Environment.SetEnvironmentVariable("REVIEWLOOP_HOME", Repo);
        Assert.Throws<InvalidDataException>(() => op.Lock());
        Assert.False(Directory.Exists(Path.Join(Repo, "operator")));
        Environment.SetEnvironmentVariable("REVIEWLOOP_HOME", old);
        var alias = Path.Join(root.FullName, "alias");
        try { Directory.CreateSymbolicLink(alias, RunRoot); }
        catch (Exception ex) when (OperatingSystem.IsWindows() && ex is UnauthorizedAccessException or IOException)
        {
            // Developer Mode is optional. Junctions also resolve through
            // DirectoryInfo.ResolveLinkTarget on standard Windows accounts.
            var info = new System.Diagnostics.ProcessStartInfo(Path.Combine(Environment.SystemDirectory, "cmd.exe"))
            { UseShellExecute = false, CreateNoWindow = true };
            foreach (var arg in new[] { "/d", "/c", "mklink", "/J", alias, RunRoot }) info.ArgumentList.Add(arg);
            using var process = System.Diagnostics.Process.Start(info)!;
            process.WaitForExit();
            Assert.Equal(0, process.ExitCode);
        }
        try
        {
            var path = Path.Join(alias, "run-v1.json");
            Assert.Equal(Id, Runs.Id(path));
            Register(path);
            Assert.Empty(Status(before.Text("Cursor")).Object("Changes").Strings("Lines"));
        }
        finally { Directory.Delete(alias); }
    }

    [Theory]
    [InlineData("critic", null)]
    [InlineData("reassess", null)]
    [InlineData("pause", "AfterRole")]
    [InlineData("message", "Fixer,Architect")]
    public void PublishingIsImmutableRetryableAndBounded(string action, string? target)
    {
        var id = Guid.NewGuid().ToString();
        var request = new Intervention(action, "evidence", target, RequestId: id);
        Assert.Equal(id, Send(request));
        var snapshot = File.ReadAllBytes(FileFor(id));
        var normalized = action switch { "message" => "Architect,Fixer", "pause" => "afterrole", _ => target };
        Assert.Equal(id, Send(request with { Target = normalized }));
        Assert.Throws<InvalidOperationException>(() => Send(request with { Message = "different" }));
        Assert.Throws<InvalidOperationException>(() => Send(request, user: false));
        Assert.Throws<ArgumentException>(() => Send(request with { Message = new string('x', 4001) }));
        Assert.Throws<ArgumentException>(() => Send(request with { Message = " " }));
        Assert.Equal(snapshot, File.ReadAllBytes(FileFor(id)));
        Assert.Empty(op.Requests);
        Import();
        Import();
        Assert.Equal(id, Assert.Single(op.Requests).Text("Id"));
        Assert.Equal(action is "message" or "reassess" ? 1 : 0, op.Data.Object("Revisions").Number("Architect"));
    }

    [Theory]
    [InlineData("critic", null)]
    [InlineData("reassess", null)]
    [InlineData("message", "Architect")]
    [InlineData("pause", "BeforeCommit")]
    public void StatusAndImportApplyIdenticalRequestValidationExactlyOnce(string action, string? target)
    {
        var wrong = Send(new(action, "WRONG", target));
        var bad = Send(new(action, "BAD", target));
        var version = Send(new(action, "VERSION", target));
        var stale = Runs.Read(FileFor(wrong));
        stale["Run"]!["RunId"] = "another-run";
        Write(FileFor(wrong), stale);
        var malformed = Runs.Read(FileFor(bad));
        if (action == "pause") malformed["Target"]!["CallId"] = 123;
        else malformed["To"] = JsonNode.Parse("[null]");
        Write(FileFor(bad), malformed);
        var unknown = Runs.Read(FileFor(version));
        unknown["Version"] = 5;
        Write(FileFor(version), unknown);
        File.WriteAllText(FileFor("invalid"), "{");
        File.WriteAllText(Path.Join(op.Mailbox, ".unpublished.tmp"), "{");
        var expected = new Dictionary<string, string>
        {
            [wrong] = "run identity mismatch",
            [bad] = "invalid request",
            [version] = "unknown request version",
            ["invalid"] = "invalid request"
        };
        var before = Directory.GetFiles(op.Mailbox).ToDictionary(p => p, File.ReadAllBytes);
        var status = Status();
        Assert.Equal(4, status.Array("Requests").Count);
        foreach (var item in status.Rows("Requests"))
        {
            Assert.Equal("invalid", item.Text("Status"));
            Assert.Equal(expected[item.Text("Id")], item.Text("Reason"));
        }
        Assert.Empty(op.Requests);
        foreach (var (file, bytes) in before) Assert.Equal(bytes, File.ReadAllBytes(file));
        Import();
        Import();
        Assert.Equal(4, op.Data.Array("Requests").Count);
        Assert.Empty(Status().Array("Requests"));
        foreach (var r in op.Requests) Assert.Equal(expected[r.Text("Id")], r.Text("Rejection"));
        Assert.Equal(0, op.Data.Object("Revisions").Number("Architect"));
        op.Data["Version"] = 5;
        Assert.Throws<InvalidDataException>(() => op.Import());
    }

    [Fact]
    public void NewCriticRequestsAreNotConsumedByEarlierBindings()
    {
        var first = Send(new("critic", "A"));
        var second = Send(new("critic", "B"));
        Import();
        var ids = op.Due("Critic").Select(r => r.Text("Id")).ToArray();
        Assert.Equal(new[] { first, second }.Order(), ids.Order());
        var later = Send(new("critic", "LATER"));
        Import();
        op.Deliver("Critic", "one", ids);
        Assert.Equal(later, Assert.Single(op.Due("Critic")).Text("Id"));
        op.Deliver("Critic", "two", [later]);
        Assert.Empty(op.Due("Critic"));
        Assert.All(op.Requests, r =>
        {
            Assert.Equal("handled", r.Text("Status"));
            Assert.Equal(r.Text("Id") == later ? "two" : "one", r.Text("CallId"));
            Assert.Empty(r.Array("Deliveries"));
        });
        Assert.Equal(0, op.Data.Object("Revisions").Number("Architect"));
    }

    [Fact]
    public void CommitCutoffDefersMessagesButKeepsTargetedReassessmentVisible()
    {
        op.Data["Boundary"] = Node(new { Kind = "commit" });
        Save();
        var id = Send(new("message", "late", "Architect", true));
        var reassess = Send(new("reassess", "recheck"));
        Import();
        Assert.Equal(reassess, Assert.Single(op.Requests).Text("Id"));
        Assert.True(op.Reassessment);
        op.Deliver("Architect", "assessment", [reassess]);
        op.Data["Boundary"] = null;
        Import();
        Assert.True(op.Required("Architect"));
        Assert.Equal(id, Assert.Single(op.Due("Architect")).Text("Id"));
        Assert.Throws<InvalidDataException>(() => op.Finish());
        op.Deliver("Architect", "next", [id]);
        Assert.False(op.Required("Architect"));
    }

    [Fact]
    public void CompletionRejectsOrdinaryEvidenceAndSupersedesCriticButAllowsRetries()
    {
        var id = Guid.NewGuid().ToString();
        var request = new Intervention("message", "ordinary", "Fixer", RequestId: id);
        Send(request);
        Import();
        op.Data["Boundary"] = Node(new { Kind = "completion" });
        Save();
        Assert.Throws<InvalidOperationException>(() => Send(new("message", "late", "Reviewer")));
        Assert.Equal(id, Send(request));
        var critic = Send(new("critic", "procedure"));
        var reassess = Send(new("reassess", "late evidence"));
        Import();
        Assert.True(op.Reassessment);
        op.Deliver("Architect", "last", [reassess]);
        op.Finish();
        state["Status"] = "completed";
        Save();
        Assert.Equal("superseded", op.Requests.Single(r => r.Text("Id") == critic).Text("Status"));
        Assert.Equal("rejected", op.Requests.Single(r => r.Text("Id") == id).Array("Deliveries")[0].Text("Status"));
        Assert.Throws<InvalidOperationException>(() => Send(new("critic", "another")));
        Assert.Equal(id, Send(request));
        Assert.Empty(Status().Array("Requests"));
    }

    [Fact]
    public void PausesCoalesceAtSafeBoundariesAndRemainPendingAcrossInterruptedWork()
    {
        Send(new("pause", "halt", "AfterRole"));
        Send(new("pause", "halt too", "AfterRound"), false);
        Import();
        foreach (var key in new[] { "ActiveRoleCall", "ActiveHostGateRecovery", "PendingCommit" })
        {
            state[key] = new JsonObject();
            Assert.Empty(op.Pauses("AfterRole"));
            state[key] = null;
        }
        op.Data["InterruptedFixerCall"] = new JsonObject();
        Assert.Empty(op.Pauses("AfterRole"));
        op.Data["InterruptedFixerCall"] = null;
        var due = op.Pauses("AfterRole");
        Assert.Equal(2, due.Length);
        Assert.Contains(due, r => r.Flag("UserPause"));
        Assert.Contains(due, r => !r.Flag("UserPause"));
        foreach (var r in due) r["Status"] = "reached";
        Save();
        Assert.Empty(new Operator(Runs.Read(FileName).AsObject()).Pauses("AfterRole"));
    }

    [Fact]
    public void MissedPauseRetainsRequestedAndReachedBoundariesAndRequiresCurrentRelease()
    {
        state["Stage"] = "committing";
        state["PendingCommit"] = Node(new { PreHead = "head" });
        op.Data["Boundary"] = Node(new { Kind = "commit" });
        Save();
        var id = Send(new("pause", "Please inspect", "BeforeCommit"));
        Import();
        var reached = Assert.Single(op.Pauses("CommitRecovery"));
        Assert.True(reached.Flag("Missed"));
        reached["Status"] = "reached";
        reached["Reached"] = "CommitRecovery";
        var release = Guid.NewGuid().ToString();
        op.Data["Pause"] = Node(new
        {
            At = "CommitRecovery",
            Stage = "committing",
            RequestIds = new[] { id },
            UserPauseId = release,
            Backup = "PRIVATE_BACKUP"
        });
        state["Status"] = "paused";
        Save();
        var status = Status();
        var pause = status.Object("Saved").Object("Pause");
        var item = Assert.Single(pause.Rows("Requests"));
        Assert.Equal("BeforeCommit", item.Text("PauseAt"));
        Assert.Equal("CommitRecovery", item.Text("Reached"));
        Assert.True(item.Flag("Missed"));
        Assert.Equal(release, pause.Text("UserPauseId"));
        Assert.Equal(["Please inspect"], pause.Strings("Reasons"));
        Assert.Empty(status.Array("Requests"));
        Assert.DoesNotContain("PRIVATE_BACKUP", status.ToJsonString());
        Assert.Throws<InvalidOperationException>(() => Runs.Resume(Id, null));
        Assert.Throws<InvalidOperationException>(() => Runs.Resume(Id, Guid.NewGuid().ToString()));
        Assert.Equal(["--repo", Repo], Runs.Resume(Id, release));
        using var implicitResume = new RunSession();
        Assert.Throws<InvalidOperationException>(() => implicitResume.CheckResume(FileName, Repo, "main"));
        Assert.Throws<InvalidOperationException>(() => implicitResume.CheckResume("", Repo, "main"));
        using var explicitResume = new RunSession { ExpectedId = Id, Release = release };
        explicitResume.CheckResume(FileName, Repo, "main");
        reached["UserPause"] = false;
        op.Data.Object("Pause")["UserPauseId"] = "";
        Save();
        Assert.Throws<InvalidDataException>(() => implicitResume.CheckResume(FileName, Repo, "main"));
        state["Status"] = "running";
        Save();
        Assert.Null(Status()["Saved"]!["Pause"]);
    }

    [Fact]
    public async Task PublicStatusAndConcurrentPauseIdsRemainIdempotent()
    {
        using var command = new Fixture(Runs.Home);
        var json = await command.Cli(0, "status", Id);
        Assert.DoesNotContain('\n', json);
        Assert.Equal("initialized", JsonNode.Parse(json)!["Saved"].Text("Phase"));
        var error = JsonNode.Parse(await command.Cli(1, "status", "missing"));
        Assert.NotEmpty(error.Text("Error"));
        Assert.Contains("--since", await command.Cli(0, "--help"));
        var id = Guid.NewGuid().ToString();
        Task<string> Publish() => command.Cli(0, "pause", Id, "AfterRole", "Halt", "--id", id);
        Assert.All(await Task.WhenAll(Publish(), Publish(), Publish()), actual => Assert.Equal(id, actual));
        Assert.Single(Directory.GetFiles(op.Mailbox, "*.json"));
        Import();
        Assert.Equal(id, Assert.Single(op.Requests).Text("Id"));
    }
}
