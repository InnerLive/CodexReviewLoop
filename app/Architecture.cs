using System.Text.Json.Nodes;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal sealed partial class Engine
{
    JsonObject Work => state.Object("ArchitectWork");
    IEnumerable<JsonObject> Open => Work.Rows("Orders").Where(x => x.Text("status") == "open");
    int Revision => op.Data.Object("Revisions").Number("Architect");

    // Preview the entire response before changing any durable order or goal.
    internal static JsonObject Preview(JsonObject work, JsonObject result, string phase, string[] selected, bool requireSelection)
    {
        var next = work.DeepClone().AsObject();
        var orders = next.Array("Orders");
        var seen = new HashSet<string>(StringComparer.Ordinal);
        void Revise()
        {
            next["Revision"] = next.Number("Revision") + 1;
            next["OverallAssessment"] = null;
        }
        if (phase == "orientation")
        {
            next["Goal"] = result["goal"]!.DeepClone();
            Revise();
        }
        bool changed = false;
        foreach (var order in result.Rows(result.ContainsKey("orders") ? "orders" : "newOrders"))
        {
            string id = order.Text("id");
            if (!seen.Add(id)) throw new InvalidDataException($"Duplicate architecture work ID '{id}'.");
            var old = next.Rows("Orders").SingleOrDefault(o => o.Text("id") == id);
            if (old != null && old.Text("status") != "open") throw new InvalidDataException($"Architecture work '{id}' is already closed.");
            var value = order.DeepClone().AsObject();
            value["status"] = "open";
            value["outcomeEvidence"] = "";
            if (JsonNode.DeepEquals(value, old)) continue;
            if (old == null) orders.Add(value);
            else orders[orders.IndexOf(old)] = value;
            changed = true;
        }
        if (changed) Revise();
        var open = next.Rows("Orders").Where(o => o.Text("status") == "open").Select(o => o.Text("id")).ToHashSet();
        if (phase == "advice")
        {
            var ids = result.Strings("selectedWorkIds");
            if (ids.Distinct().Count() != ids.Length || ids.Any(id => !open.Contains(id)) || requireSelection && ids.Length == 0)
                throw new InvalidDataException("Select unique open work IDs. Without findings, select at least one.");
        }
        if (phase is "assessment" or "completion")
        {
            seen.Clear();
            foreach (var outcome in result.Rows("workOutcomes"))
            {
                var id = outcome.Text("id");
                if (!seen.Add(id) || !open.Contains(id) || string.IsNullOrWhiteSpace(outcome.Text("evidence")))
                    throw new InvalidDataException("Each outcome must identify one open order with evidence.");
            }
            if (result.Flag("accept") && selected.Except(seen).Any())
                throw new InvalidDataException("Acceptance must explicitly assess every selected architecture work item.");
            if (result.Flag("goalComplete") && (!result.Flag("accept") || !open.SetEquals(seen)))
                throw new InvalidDataException("Overall completion requires acceptance and outcomes for every open order.");
            if (phase == "completion" && !result.Flag("goalComplete") && open.Count == 0)
                throw new InvalidDataException("Architect withheld overall completion without identifying necessary work.");
        }
        return next;
    }

    void RequalifyExecution(bool changedTask)
    {
        if (state["PreparedRoleResult"] != null)
            throw new InvalidOperationException("Apply the prepared result with the original settings before changing execution context.");
        if (changedTask && (state["ActiveRoleCall"] != null || state["ActiveHostGateRecovery"] != null))
            throw new InvalidOperationException("Recover the interrupted command before changing the assignment.");
        if (state["ActiveRoleCall"] == null && state["PendingCommit"] == null && state["ActiveHostGateRecovery"] == null) Check();
        Report("Execution settings changed. Requalifying review and architecture evidence.");
        state["NeedsReview"] = true;
        state["CleanPasses"] = 0;
        state["CleanHead"] = "";
        Work["OverallAssessment"] = null;
        if (Stage == "committing")
        {
            var pending = state.Object("PendingCommit");
            if (repo.Head != pending.Text("PreHead"))
            {
                if (changedTask) throw new InvalidOperationException("Finish recording the existing commit before changing the assignment.");
                pending["NeedsCurrentGates"] = true;
                return;
            }
            repo.Unstage(pending);
            state["PendingCommit"] = null;
            Stage = "testing";
        }
        else if (Stage is "verified" or "tested") Stage = "testing";
        else if (Stage is "completed" or "completing" or "completion_assessment" or "completion_gates" or "clean_review")
            Stage = "initialized";
        else if (Stage == "classifying") Stage = "reviewing";
        op.Data["Boundary"] = null;
        if (!changedTask) return;
        foreach (var order in Work.Rows("Orders"))
        {
            order["status"] = "open";
            order["outcomeEvidence"] = "";
        }
        Work["Goal"] = null;
        state["Sessions"] = new JsonObject();
        if (Stage == "strategy_ready") Stage = "planning";
    }

    bool GoalAccepted => Work["OverallAssessment"] is JsonObject a && a.Number("Revision") == Work.Number("Revision")
        && a.Number("OperatorRevision") == Revision && !Open.Any() && !op.Due("Architect").Any()
        && JsonNode.DeepEquals(a["Snapshot"], state["Expected"]);

    void ApplyAssessment()
    {
        var result = state.Object("Assessment");
        Work["OverallAssessment"] = null;
        if (result.Number("WorkRevision") != Work.Number("Revision")) return;
        foreach (var outcome in result.Rows("workOutcomes"))
        {
            var order = Open.Single(o => o.Text("id") == outcome.Text("id"));
            order["status"] = outcome.Text("status");
            order["outcomeEvidence"] = outcome.Text("evidence");
        }
        if (result.Array("workOutcomes").Count > 0) Work["Revision"] = Work.Number("Revision") + 1;
        if (result.Flag("goalComplete") && !Open.Any())
            Work["OverallAssessment"] = Node(new
            {
                Revision = Work.Number("Revision"),
                OperatorRevision = result.Number("OperatorRevision"),
                Snapshot = state["Expected"],
                Summary = result.Text("summary")
            });
    }
}
