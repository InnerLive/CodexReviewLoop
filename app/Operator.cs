using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal record Intervention(string Action, string Message, string? Target = null, bool Required = false, string? RequestId = null);

internal sealed class Operator(JsonObject state)
{
    internal JsonObject Data => state.Object("Operator") is { } data && data.Number("Version") == 1
        ? data : throw new InvalidDataException("Unknown operator state version.");
    internal IEnumerable<JsonObject> Requests => Data.Rows("Requests");
    internal JsonObject Identity => state.Pick("RunId", "RepoPath", "Branch", "ReviewBase", "ReviewBaseCommit", "RunRoot", "CreatedAt");
    internal string Mailbox
    {
        get
        {
            var path = Path.Combine(Runs.Home, "operator", Hash(Identity.ToJsonString()));
            Runs.RequireExternal(path, state.Text("RepoPath"));
            return path;
        }
    }

    internal static string Summary(string text)
    {
        var plain = Regex.Replace(Plain(text), @"\s+", " ");
        if (plain.Length <= 240) return plain;
        return plain[..(char.IsHighSurrogate(plain[236]) ? 236 : 237)] + "...";
    }

    internal IDisposable Lock()
    {
        if (OperatingSystem.IsWindows()) Directory.CreateDirectory(Mailbox);
        else Directory.CreateDirectory(Mailbox, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var timer = Stopwatch.StartNew();
        while (true)
        {
            try { return File.Open(Path.Combine(Mailbox, "mailbox.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None); }
            catch (IOException) when (timer.Elapsed.TotalSeconds < 15) { Thread.Sleep(30); }
        }
    }

    static string Canonical(string? input, params string[] choices) =>
        choices.FirstOrDefault(c => c.Equals(input?.Trim(), StringComparison.OrdinalIgnoreCase))
        ?? throw new ArgumentException("Expected one of " + string.Join(", ", choices));

    internal static JsonObject Envelope(string id, Intervention command, bool user, bool dashboard)
    {
        if (string.IsNullOrWhiteSpace(command.Message) || command.Message.Length > 4000)
            throw new ArgumentException("Message must contain 1 to 4000 characters.");
        var kind = command.Action switch
        {
            "message" or "pause" => command.Action,
            "critic" => "critic_request",
            "reassess" => "architect_reassessment",
            _ => throw new ArgumentException("Unknown intervention.")
        };
        if (kind != "message" && command.Required || kind is "critic_request" or "architect_reassessment" && command.Target != null)
            throw new ArgumentException("Unsupported intervention option.");
        string[] to = kind switch
        {
            "message" => (command.Target ?? "").Split(',').Select(s => Canonical(s, "Reviewer", "Architect", "Fixer")).Distinct().Order().ToArray(),
            "architect_reassessment" => ["Architect"],
            _ => []
        };
        var at = kind == "pause" ? Canonical(command.Target, "AfterRole", "AfterRound", "BeforeCommit", "BeforeCompletion") : "";
        return Node(new
        {
            Version = 1,
            Id = id,
            Kind = kind,
            Sender = dashboard ? "dashboard" : user ? "cli" : "agent",
            command.Message,
            PauseAt = at,
            UserPause = kind == "pause" && (user || dashboard),
            To = to,
            RequireDelivery = kind == "architect_reassessment" || command.Required
        }).AsObject();
    }

    internal static string Publish(Run run, Intervention command, bool user, bool dashboard)
    {
        var path = Runs.Load(run.Id).Path;
        var op = new Operator(Runs.Read(path).AsObject());
        _ = op.Data;
        var id = (command.RequestId == null ? Guid.NewGuid() : Guid.Parse(command.RequestId)).ToString();
        var request = Envelope(id, command, user, dashboard);
        request["Run"] = op.Identity;
        using var guard = op.Lock();
        var current = Runs.Read(path).AsObject();
        if (!JsonNode.DeepEquals(op.Identity, new Operator(current).Identity)) throw new InvalidDataException("Run identity changed.");
        var file = Path.Combine(op.Mailbox, id + ".json");
        if (File.Exists(file))
        {
            var old = Runs.Read(file).AsObject();
            old.Remove("Target");
            if (!JsonNode.DeepEquals(old, request)) throw new InvalidOperationException("Request ID already has different content.") { Data = { ["code"] = "requestConflict" } };
            return id;
        }
        if (current.Text("Status") == "completed" || command.Action == "message" && current["Operator"]?["Boundary"].Text("Kind") == "completion")
            throw new InvalidOperationException("Completion is sealed.") { Data = { ["code"] = "sealed" } };
        if (command.Action == "pause")
            request["Target"] = Node(new
            {
                Cycle = current.Number("ReviewCycle"),
                Stage = current.Text("Stage"),
                Boundary = current["Operator"]?["Boundary"].Text("Kind") ?? "",
                CallId = current["ActiveRoleCall"].Text("CallId")
            });
        Write(file, request, false);
        return id;
    }

    IEnumerable<JsonObject> Unseen()
    {
        if (!Directory.Exists(Mailbox)) yield break;
        var seen = Requests.Select(r => r.Text("Id")).ToHashSet();
        foreach (var file in Directory.EnumerateFiles(Mailbox, "*.json").Order(StringComparer.Ordinal))
        {
            var id = Path.GetFileNameWithoutExtension(file);
            if (seen.Contains(id)) continue;
            JsonObject r;
            string reason = "invalid request";
            try
            {
                r = Runs.Read(file).AsObject();
                if (r.Number("Version") != 1)
                {
                    reason = "unknown request version";
                    throw new InvalidDataException();
                }
                if (!JsonNode.DeepEquals(Identity, r["Run"]))
                {
                    reason = "run identity mismatch";
                    throw new InvalidDataException();
                }
                if (!Guid.TryParseExact(id, "D", out var guid) || guid.ToString() != id || r.Text("Id") != id
                    || r.Text("Sender") is not ("cli" or "agent" or "dashboard"))
                    throw new InvalidDataException();
                string action = r.Text("Kind") switch { "critic_request" => "critic", "architect_reassessment" => "reassess", var other => other };
                if (r.Array("To").Any(n => n == null)) throw new InvalidDataException();
                var target = action switch { "pause" => r.Text("PauseAt"), "message" => string.Join(",", r.Strings("To")), _ => null };
                var expected = Envelope(id, new(action, r.Text("Message"), target, action == "message" && r.Flag("RequireDelivery")),
                    r.Text("Sender") != "agent", r.Text("Sender") == "dashboard");
                expected["Run"] = Identity;
                if (action == "pause")
                {
                    var t = r.Object("Target");
                    if (t["Cycle"] == null || t.Number("Cycle") < 0 || t.Number("Cycle") > state.Number("ReviewCycle") ||
                        string.IsNullOrWhiteSpace(t.Text("Stage")) ||
                        t.Text("Boundary") is not ("" or "commit" or "completion")) throw new InvalidDataException();
                    expected["Target"] = Node(new
                    {
                        Cycle = t.Number("Cycle"),
                        Stage = t.Text("Stage"),
                        Boundary = t.Text("Boundary"),
                        CallId = t.Text("CallId")
                    });
                }
                if (!JsonNode.DeepEquals(expected, r)) throw new InvalidDataException();
            }
            catch (Exception e) when (e is JsonException or InvalidDataException or InvalidOperationException or ArgumentException or FormatException or OverflowException)
            {
                r = Node(new { Id = id, Sender = "unknown", Kind = "invalid", Message = "", Rejection = reason, To = Array.Empty<string>() }).AsObject();
            }
            yield return r;
        }
    }

    internal void Import()
    {
        foreach (var r in Unseen())
        {
            if (Data["Boundary"] != null && r.Text("Kind") == "message") continue;
            r["Deliveries"] = Node(r.Strings("To").Select(role => new { Role = role, Status = "pending", CallId = "" }));
            if (r.Text("Kind") is "pause" or "critic_request") r["Status"] = "pending";
            if (r.Text("Kind") == "invalid") r["Status"] = "rejected";
            foreach (var role in r.Strings("To"))
            {
                var revisions = Data.Object("Revisions");
                revisions[role] = revisions.Number(role) + 1;
            }
            Data.Array("Requests").Add(r);
        }
    }

    internal IEnumerable<JsonObject> Due(string role, string? phase = null) => Requests.Where(r => role == "Critic"
        ? r.Text("Kind") == "critic_request" && r.Text("Status") == "pending"
        : !(phase == "orientation" && r.Text("Kind") == "architect_reassessment")
            && r.Rows("Deliveries").Any(d => d.Text("Role") == role && d.Text("Status") == "pending"));
    internal bool Required(string role) => Due(role).Any(r => r.Flag("RequireDelivery"));
    internal bool Reassessment => Due("Architect").Any(r => r.Text("Kind") == "architect_reassessment");
    internal void Deliver(string role, string callId, string[] ids)
    {
        foreach (var r in Due(role).Where(r => ids.Contains(r.Text("Id"))))
        {
            var d = role == "Critic" ? r : r.Rows("Deliveries").Single(d => d.Text("Role") == role);
            d["Status"] = role == "Critic" ? "handled" : "delivered";
            d["CallId"] = callId;
        }
    }

    internal void Finish()
    {
        foreach (var r in Requests)
        {
            if (r.Text("Status") == "pending") r["Status"] = "superseded";
            foreach (var d in r.Rows("Deliveries").Where(d => d.Text("Status") == "pending"))
            {
                if (r.Flag("RequireDelivery")) throw new InvalidDataException("Required operator evidence is still pending.");
                d["Status"] = "rejected";
            }
        }
    }

    internal JsonObject[] Pauses(string at)
    {
        if (state["ActiveRoleCall"] != null || state["ActiveHostGateRecovery"] != null ||
            Data["InterruptedFixerCall"] != null || state["PendingCommit"] != null && at != "CommitRecovery") return [];
        var stage = state.Text("Stage");
        return Requests.Where(r =>
        {
            if (r.Text("Kind") != "pause" || r.Text("Status") != "pending") return false;
            var target = r.Object("Target");
            var decision = ReviewCycle.Pause(r.Text("PauseAt"), at, target.Text("Boundary"), target.Text("Stage"),
                ReviewCycle.IsBoundary(stage) || ReviewCycle.IsRetrospective(stage) || at == "AfterRound", state["PendingCommit"] != null,
                state.Number("ReviewCycle"), target.Number("Cycle"));
            r["Missed"] = decision == PauseDecision.Missed;
            return decision != PauseDecision.Wait;
        }).ToArray();
    }

    internal static JsonObject ReadStatus(Run run, string? cursor = null) =>
        new Operator(Runs.Read(Runs.Load(run.Id).Path).AsObject()).Status(cursor);

    internal JsonObject Status(string? cursor)
    {
        var saved = state.Pick("Status", "UpdatedAt", "ReviewCycle", "ReviewCyclesThisInvocation", "CurrentHead");
        saved["Run"] = Identity;
        saved["Phase"] = state.Text("Stage");
        if (state["ModelSettings"]?["Tier"] is { } tier) saved["ModelTier"] = tier.DeepClone();
        if (state["ActiveRoleCall"] is { } active) saved["ActiveRole"] = active.Pick("Role", "CallId", "StartedAt");
        var work = state.Pick("ActiveFindingIds", "ActiveWorkIds", "ActiveFixAttempt");
        foreach (var name in new[] { "ActiveFindingIds", "ActiveWorkIds" })
            if (work[name] is JsonArray { Count: 0 }) work.Remove(name);
        foreach (var key in new[] { "RetainedCandidate", "PendingCommit" })
        {
            if (state[key] is not { } candidate) continue;
            var item = candidate.Pick("PreHead", "Tree", "Commit", "Attempt", "ClusterId",
                "ExpectedTree", "ExpectedCommit", "PatchFingerprint", "NeedsCurrentGates");
            var snapshot = candidate["Snapshot"] ?? candidate["Before"] ?? candidate["Backup"]?["Snapshot"];
            if (snapshot != null) item["Snapshot"] = snapshot.Pick("Head", "Fingerprint");
            work[key] = item;
        }
        var recovery = new[] { "ActiveHostGateRecovery", "PartialFixRecovery", "RefFailure", "BlockedCleanup", "Interrupted" }
            .Where(k => state[k] != null).ToList();
        if (Data["InterruptedFixerCall"] != null) recovery.Add("InterruptedFixerCall");
        if (recovery.Count != 0) work["Recovery"] = Node(recovery);
        if (work.Count != 0) saved["Work"] = work;
        if (state.Text("Status") == "paused")
        {
            var pause = Data.Object("Pause");
            var reasons = Requests.Where(r => pause.Strings("RequestIds").Contains(r.Text("Id"))).ToArray();
            var view = pause.Pick("At", "Stage", "UserPauseId");
            view["Requests"] = Node(reasons.Select(r => r.Pick("Id", "PauseAt", "Reached", "Missed")));
            view["Reasons"] = Node(reasons.Select(r => Summary(r.Text("Message"))));
            saved["Pause"] = view;
        }
        var pending = Pending();
        var root = state.Text("RunRoot");
        var path = Path.Combine(root, "terminal.log");
        var hasLog = File.Exists(path);
        var time = hasLog ? File.GetLastWriteTimeUtc(path) : Checkpoint.ReadStamp(state.Text("UpdatedAt")).UtcDateTime;
        var result = Node(new
        {
            Saved = saved,
            Requests = pending,
            Observed = new
            {
                At = Stamp,
                LastActivity = new { At = time, AgeSeconds = Math.Max(0, (DateTime.UtcNow - time).TotalSeconds), Source = hasLog ? "terminal.log LastWriteTimeUtc" : "checkpoint UpdatedAt" }
            }
        }).AsObject();
        var lease = Repository.LeaseStatus(state.Text("RepoPath"), distinguishMissing: true);
        if (lease is "held" or "free") result.Object("Observed")["RepositoryLease"] = lease;
        Terminal.Read(result, root, Hash(Identity.ToJsonString()), cursor);
        Safe.Clean(result);
        return result;
    }

    internal JsonArray Pending()
    {
        var pending = new JsonArray();
        foreach (var r in Requests)
        {
            if (r["Rejection"] != null) continue;
            var to = r.Rows("Deliveries").Where(d => d.Text("Status") == "pending").Select(d => d.Text("Role")).ToArray();
            if (to.Length == 0 && r.Text("Status") != "pending") continue;
            var item = r.Pick("Id", "Sender", "Kind", "To", "PauseAt", "RequireDelivery", "UserPause");
            item["Message"] = Summary(r.Text("Message"));
            item["PendingTo"] = Node(to); item["Source"] = "checkpoint"; item["Status"] = "pending"; pending.Add(item);
        }
        foreach (var r in Unseen())
        {
            if (r["Rejection"] != null)
                pending.Add(Node(new { Id = r.Text("Id"), Source = "mailbox", Status = "invalid", Reason = r.Text("Rejection") }));
            else
            {
                var item = r.Pick("Id", "Sender", "Kind", "To", "PauseAt", "RequireDelivery", "UserPause");
                item["Message"] = Summary(r.Text("Message"));
                item["Source"] = "mailbox"; item["Status"] = "published"; pending.Add(item);
            }
        }
        return pending;
    }
}
