using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ReviewLoop;

internal sealed partial class Repository
{
    static JsonArray Delta(JsonObject previous, JsonObject next)
    {
        static string[] Validated(JsonObject snapshot)
        {
            var rows = Values(snapshot["Refs"]);
            if (rows.Any(row => !Regex.IsMatch(row, @"\Arefs/[^ ]+ (?:[a-f0-9]{40}|[a-f0-9]{64}) (?:refs/[^ ]+)?\z")) ||
                rows.Select(row => row.Split(' ')[0]).Distinct(StringComparer.Ordinal).Count() != rows.Length ||
                RefHash(rows) != Required(snapshot, "RefsFingerprint"))
                throw new InvalidDataException("Invalid repository ref inventory.");
            return rows;
        }

        var before = Validated(previous);
        var after = Validated(next);
        var result = new JsonArray();
        foreach (var row in before.Except(after, StringComparer.Ordinal))
            result.Add(new JsonObject { ["Change"] = "Removed", ["Row"] = row });
        foreach (var row in after.Except(before, StringComparer.Ordinal))
            result.Add(new JsonObject { ["Change"] = "Added", ["Row"] = row });
        return result;
    }

    static JsonObject Binding(string path) => new() { ["Path"] = path, ["Sha256"] = FileHash(path) };

    public void RecordRefFailure(JsonObject state, JsonObject before, string callId, string runRoot)
    {
        if (state["RefFailure"] != null) throw new InvalidOperationException("Unresolved Fixer ref-identity failure.");
        var after = Snapshot();
        var changed = IdentityFields.Where(k => k != "Branch" && !JsonNode.DeepEquals(before[k], after[k])).ToArray();
        if (changed.Length == 0) return;
        var path = Path.Combine(runRoot, $"fixer-{Guid.NewGuid():N}-repository-identity-failure.json");
        var failure = new JsonObject
        {
            ["CallId"] = callId,
            ["ObservedAt"] = Checkpoint.Stamp,
            ["ChangedFields"] = Checkpoint.Node(changed),
            ["BeforeInventoryAvailable"] = true,
            ["AfterInventoryAvailable"] = true,
            ["Before"] = before.Pick(IdentityFields),
            ["After"] = after.Pick(IdentityFields),
            ["RefDelta"] = Delta(before, after)
        };
        Checkpoint.Write(path, failure, replace: false);
        var binding = Binding(path);
        state["RefFailure"] = binding;
        if (state["ActiveRoleCall"] is JsonObject active)
        {
            active["RepositoryIdentityFailure"] = binding.DeepClone();
            active["FailedRefIdentity"] = before.Pick(IdentityFields);
            active["CallId"] = callId;
        }
    }

    // A package authorizes one literal ref delta, never a successful Fixer
    // outcome. The caller persists the returned transition in one checkpoint.
    public JsonObject Requalify(JsonObject state, string statePath, string evidencePath, bool dryRun)
    {
        static void Require(bool ok, string detail)
        {
            if (!ok) throw new InvalidDataException("External-ref requalification failed: " + detail);
        }
        static JsonObject Read(string path) =>
            JsonNode.Parse(File.ReadAllBytes(path), documentOptions: ProcessEvents.Strict)!.AsObject();

        var proof = Binding(evidencePath);
        var sha = proof.Text("Sha256");
        var evidence = Read(evidencePath);
        var stateHash = FileHash(statePath);
        var acks = state["ExternalRefRequalifications"]?.AsArray() ?? new JsonArray();
        var ack = acks.SingleOrDefault(a => a.Text("EvidenceSha256") == sha)?.AsObject();
        var active = ack == null ? Object(state, "ActiveRoleCall") : Object(ack, "FailedCall");
        var failure = Object(active, "RepositoryIdentityFailure");
        var ledger = Object(evidence, "Ledger");
        var root = Required(state, "RunRoot");
        var expectedLedger = Path.Combine(Path.GetDirectoryName(root)!, "ledger-v2.json");
        Require(active.Text("Role") == "Fixer" &&
            (ack == null ? state.Text("Status") == "failed" && JsonNode.DeepEquals(failure, state["RefFailure"])
                : state.Text("Stage") == "review_round_requested" && state["ActiveRoleCall"] == null),
            "expected a failed pending Fixer or an unadvanced acknowledgement.");
        Require(evidence.Text("SchemaVersion") == "1.0" && evidence.Flag("OperatorApproved") &&
            evidence.Text("RepoPath") == Root && state.Text("RepoPath") == Root &&
            evidence.Text("RunId") == Required(state, "RunId") &&
            evidence.Text("CallId") == Required(active, "CallId") &&
            evidence.Text("ReviewBaseCommit") == Required(state, "ReviewBaseCommit") &&
            JsonNode.DeepEquals(failure, evidence["Failure"]), "approval is not bound to this run, call and failure.");
        Require(ack != null || evidence.Text("StateSha256") == stateHash ||
            dryRun && evidence.Text("StateSha256").Length == 0, "the checkpoint changed.");
        foreach (var key in new[] { "ActiveCriticCall", "ActiveHostGateRecovery", "PendingCommit", "BlockedCleanup", "PartialFixRecovery" })
            Require(state[key] == null || state[key] is JsonObject { Count: 0 }, "outstanding " + key);

        var intervening = evidence["ApprovedInterveningRefDelta"]?.AsArray() ?? new JsonArray();
        var interveningActors = evidence["InterveningActorEvidence"]?.AsArray() ?? new JsonArray();
        var external = evidence.Array("ExternalActorEvidence");
        var role = evidence.Array("RoleEvidence");
        Require(external.Count != 0 && role.Count != 0 && ledger.Text("Path") == expectedLedger &&
            (intervening.Count == 0 || interveningActors.Count != 0), "missing actor, role or ledger evidence.");
        var bindings = new List<JsonObject> { proof, failure, ledger };
        foreach (var entry in external.Concat(role).Concat(interveningActors)) bindings.Add(entry!.AsObject());
        if (ack != null) bindings.Add(Object(ack, "Receipt"));
        void VerifyProofs()
        {
            foreach (var entry in bindings)
                Require(FileHash(Required(entry, "Path")) == Required(entry, "Sha256"), "evidence file changed.");
            Require(FileHash(statePath) == stateHash, "checkpoint changed during validation.");
        }
        VerifyProofs();
        var record = Read(Required(failure, "Path"));
        var before = Object(record, "Before");
        var after = Object(record, "After");
        var expectedDelta = Delta(before, after);
        Require(record.Text("CallId") == active.Text("CallId") && record.Flag("BeforeInventoryAvailable")
            && record.Flag("AfterInventoryAvailable") && record.Array("ChangedFields").Count > 0 &&
            record.Strings("ChangedFields").All(f => f is "Refs" or "RefsFingerprint") &&
            JsonNode.DeepEquals(before, active["FailedRefIdentity"]) &&
            JsonNode.DeepEquals(before, Object(active, "Before").Pick(IdentityFields)) && expectedDelta.Count > 0 &&
            JsonNode.DeepEquals(record["RefDelta"], expectedDelta) &&
            JsonNode.DeepEquals(evidence["ApprovedRefDelta"], expectedDelta), "unapproved or inconsistent original ref delta.");
        var observed = Snapshot();
        Check(before, after, "Head", "HeadRef", "Branch");
        Check(after, observed, "Head", "HeadRef", "Branch");
        Require(JsonNode.DeepEquals(intervening, Delta(after, observed)) &&
            observed.Text("Branch") == state.Text("Branch") && observed.Text("Head") == state.Text("CurrentHead") &&
            Resolve(Required(state, "ReviewBase")) == state.Text("ReviewBaseCommit"),
            "current repository, additional refs or pinned base differ.");
        if (evidence["Candidate"] is JsonObject candidate)
            Check(candidate, observed, [.. IdentityFields, "Fingerprint", "IndexFingerprint"]);
        else Require(dryRun && evidence["Candidate"] == null, "an exact approved candidate is required.");
        if (ack != null) Check(Object(ack, "Candidate"), observed, [.. IdentityFields, "Fingerprint", "IndexFingerprint"]);
        var plan = new JsonObject
        {
            ["Status"] = ack != null ? "already_requalified" : dryRun ? "requalification_ready" : "requalified",
            ["ExitCode"] = 0,
            ["RunRoot"] = root,
            ["StatePath"] = statePath,
            ["EvidenceSha256"] = sha,
            ["StateSha256"] = stateHash,
            ["Candidate"] = observed,
            ["Failure"] = failure.DeepClone(),
            ["ApprovedRefDelta"] = expectedDelta,
            ["ApprovedInterveningRefDelta"] = intervening.DeepClone(),
            ["DryRun"] = dryRun,
            ["CandidateApproved"] = evidence["Candidate"] != null,
            ["QualificationClaim"] = false
        };
        if (dryRun || ack != null) return plan;
        var receipt = evidence.DeepClone().AsObject();
        receipt["FindingIds"] = state["ActiveFindingIds"]?.DeepClone();
        receipt["WorkIds"] = state["ActiveWorkIds"]?.DeepClone();
        receipt["PreviousStateSha256"] = stateHash;
        receipt["FailedCall"] = active.DeepClone();
        receipt["HistoricalRoleSuccess"] = false;
        receipt["QualificationClaim"] = false;
        receipt["EvidenceSha256"] = sha;
        var path = Path.Combine(root, $"external-ref-requalification-{sha}.json");
        if (File.Exists(path)) Require(JsonNode.DeepEquals(receipt, Read(path)), "conflicting receipt.");
        else Checkpoint.Write(path, receipt, replace: false);
        var receiptBinding = Binding(path);
        bindings.Add(receiptBinding);
        AssertUnchanged(observed);
        VerifyProofs();
        acks.Add(new JsonObject
        {
            ["EvidenceSha256"] = sha,
            ["Candidate"] = observed.DeepClone(),
            ["FailedCall"] = active.DeepClone(),
            ["Receipt"] = receiptBinding
        });
        state["ExternalRefRequalifications"] = acks;
        state["RequalifiedCandidate"] = observed.DeepClone();
        state["RefFailure"] = null;
        return plan;
    }
}
