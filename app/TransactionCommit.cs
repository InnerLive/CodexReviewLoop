using System.Diagnostics;
using System.Text.Json.Nodes;

namespace ReviewLoop;

internal sealed partial class Repository
{
    string CommitStep(string[] args, CancellationToken token, string? input = null)
    {
        var info = new ProcessStartInfo("git") { WorkingDirectory = Root };
        info.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        foreach (var arg in args) info.ArgumentList.Add(arg);
        var result = ProcessRunner.Run(info, "", "", 0, token, absoluteTimeoutSeconds: 300,
            displayName: "Git " + args[0], input: input);
        if (result.ExitCode != 0 || result.InputWriteFailed)
            throw new InvalidOperationException($"git {args[0]} failed: {result.Stderr} {result.InputWriteFailureReason}");
        return result.Stdout.Trim();
    }

    string VerifyStaging(JsonObject before, string tree, string? expectedIndex = null)
    {
        var current = Snapshot();
        Check(before, current, IdentityFields);
        Check(before, current, "Fingerprint", "Paths");
        var staged = Paths("diff", "--cached", "--ignore-submodules=none", "--no-renames", "--name-only", "-z", "HEAD", "--");
        if (expectedIndex != null && current.Text("IndexFingerprint") != expectedIndex ||
            !staged.Order(StringComparer.Ordinal).SequenceEqual(Values(before["Paths"])) ||
            Invoke("diff", "--quiet", "--ignore-submodules=none", "--").ExitCode != 0 ||
            Untracked().Length > 0 || tree != Git("write-tree"))
            throw new InvalidOperationException("The index does not contain exactly the verified patch.");
        return Required(current, "IndexFingerprint");
    }

    // A Fixer may stage a subset of its files. Return ownership of the
    // index without overwriting a staged version that differs from disk.
    public void NormalizeFixerIndex(JsonObject? beforeRole = null)
    {
        var staged = Paths("diff", "--cached", "--ignore-submodules=none", "--no-renames", "--name-only", "-z", "HEAD", "--");
        if (staged.Length == 0)
        {
            if (beforeRole != null) Check(beforeRole, Snapshot(), "IndexFingerprint");
            return;
        }
        var before = Snapshot();
        if (beforeRole != null) Check(beforeRole, before, IdentityFields);
        var unstaged = Paths("diff", "--ignore-submodules=none", "--no-renames", "--name-only", "-z", "--");
        if (staged.Intersect(unstaged, StringComparer.Ordinal).Any() ||
            staged.Except(Values(before["Paths"]), StringComparer.Ordinal).Any())
            throw new InvalidOperationException("The Fixer left a staged and unstaged split. Both versions have been preserved.");
        var added = Paths("diff", "--cached", "--diff-filter=A", "--no-renames", "--name-only", "-z", "HEAD", "--");
        if (added.Length > 0 && added.Intersect(Paths("ls-files", "--cached", "--ignored", "--exclude-standard", "-z"),
            StringComparer.Ordinal).Any())
            throw new InvalidOperationException("Cannot safely unstage a potentially ignored new file.");
        AssertUnchanged(before);
        CommitStep(["restore", "--source=" + Required(before, "Head"), "--staged",
            "--pathspec-from-file=-", "--pathspec-file-nul"], default, string.Join('\0', staged) + "\0");
        var after = Snapshot();
        Check(before, after, [.. IdentityFields, "Fingerprint", "Paths"]);
        if (beforeRole != null) Check(beforeRole, after, "IndexFingerprint");
        RequireCleanIndex();
    }

    // Only the loop's fully staged patch may be unstaged for reassessment.
    // In particular, never flatten a staged/unstaged split on an unrelated edit.
    public void Unstage(JsonObject pending)
    {
        var before = Object(pending, "Before");
        if (Invoke("diff", "--cached", "--quiet", "HEAD", "--").ExitCode == 0)
        {
            AssertUnchanged(before);
            return;
        }
        var tree = pending.Text("Tree");
        VerifyStaging(before, tree.Length == 0 ? Git("write-tree") : tree, tree.Length == 0 ? null : Required(pending, "StagedIndex"));
        CommitStep(["restore", "--source=" + Required(before, "Head"), "--staged", "--", "."], default);
        RequireCleanIndex();
        AssertUnchanged(before);
    }

    static string Canonical(string text) => text.ReplaceLineEndings("\n").Trim();

    void VerifyCommit(string candidate, string parent, string tree, string message, string expectedId)
    {
        if (candidate.Length != parent.Length || !candidate.All(char.IsAsciiHexDigit) ||
            expectedId.Length != 0 && candidate != expectedId ||
            Git("show", "-s", "--format=%P", candidate) != parent ||
            Git("rev-parse", candidate + "^{tree}") != tree ||
            expectedId.Length == 0 && Canonical(Git("show", "-s", "--format=%B", candidate)) != Canonical(message))
            throw new InvalidOperationException("The resulting commit does not match the verified pending commit.");
    }

    static void CheckCommittedRefs(JsonObject before, JsonObject current)
    {
        var target = Required(before, "HeadRef");
        var expected = Values(ProtectedSnapshot(before)["Refs"]).Select(row =>
        {
            var fields = row.Split(' ', 3);
            return target.Length != 0 && (fields[0] == target || fields[2] == target)
                ? $"{fields[0]} {Required(current, "Head")} {fields[2]}" : row;
        });
        if (!expected.SequenceEqual(Values(current["Refs"])))
            throw new InvalidOperationException("Protected Git refs changed during commit recovery.");
    }

    // The caller persists {Before, Message} before entering. A sealed tree
    // survives manual commit mode, and a sealed object survives a crash both
    // before and after the compare-and-swap of HEAD.
    public string Commit(JsonObject pending, Action save, bool autoCommit = true,
        Action<Action>? seal = null, CancellationToken token = default)
    {
        var before = Object(pending, "Before");
        var parent = Required(before, "Head");
        var tree = pending.Text("Tree");
        var candidate = pending.Text("Commit");
        var message = Required(pending, "Message");
        if (string.IsNullOrWhiteSpace(message) || message.Contains('\0'))
            throw new InvalidDataException("A verified commit requires a sealed message.");
        var current = Snapshot();
        Check(before, current, "Branch", "HeadRef");
        if (Required(current, "Head") == parent)
        {
            Check(before, current, IdentityFields);
            Check(before, current, "Fingerprint", "Paths");
            var paths = Values(before["Paths"]);
            if (paths.Length == 0)
            {
                AssertUnchanged(before);
                if (!Clean || tree.Length > 0 || candidate.Length > 0)
                    throw new InvalidOperationException("Unexpected pending transaction at a clean boundary.");
                seal?.Invoke(() => AssertUnchanged(before));
                return parent;
            }
            if (tree.Length == 0)
            {
                if (candidate.Length != 0) throw new InvalidDataException("A sealed commit is missing its tree.");
                if (current.Text("IndexFingerprint") == before.Text("IndexFingerprint"))
                {
                    RequireCleanIndex();
                    // Stage only paths present in the accepted snapshot. NUL
                    // delimiters handle whitespace and long path inventories.
                    CommitStep(["add", "-A", "--pathspec-from-file=-", "--pathspec-file-nul"],
                        token, string.Join('\0', paths) + "\0");
                }
                // A crash between add and save leaves a staged tree. Accept
                // only the exact full tree, never restage over a partial index.
                tree = Git("write-tree");
                var fingerprint = VerifyStaging(before, tree);
                pending["Tree"] = tree;
                pending["StagedIndex"] = fingerprint;
                save();
            }
            VerifyStaging(before, tree, Required(pending, "StagedIndex"));
            if (!autoCommit)
                throw new InvalidOperationException("The verified tree is staged. Commit with the exact PendingCommit.Message or enable AutoCommit and resume.");
            if (candidate.Length == 0)
            {
                candidate = CommitStep(["commit-tree", tree, "-p", parent], token, message);
                if (candidate.Length != parent.Length || !candidate.All(char.IsAsciiHexDigit))
                    throw new InvalidDataException("Git did not return one commit object ID.");
                pending["Commit"] = candidate;
                save();
            }
            void Advance()
            {
                VerifyCommit(candidate, parent, tree, message, candidate);
                VerifyStaging(before, tree, Required(pending, "StagedIndex"));
                CommitStep(["update-ref", "HEAD", candidate, parent], token);
            }
            if (seal == null) Advance();
            else seal(Advance);
        }
        var head = Head;
        if (head == parent || tree.Length == 0 || HeadRef() != Required(before, "HeadRef"))
            throw new InvalidOperationException("The verified HEAD transition did not take place.");
        VerifyCommit(head, parent, tree, message, candidate);
        current = Snapshot();
        Check(before, current, "HeadRef", "Branch");
        CheckCommittedRefs(before, current);
        if (head != current.Text("Head") || pending.Text("StagedIndex") != current.Text("IndexFingerprint"))
            throw new InvalidOperationException("The committed HEAD or staged index changed.");
        var status = Status();
        if (status.Length > 0 || Head != head)
            throw new InvalidOperationException($"Unexpected repository changes after commit: {Safe.Text(status)}");
        return head;
    }
}
