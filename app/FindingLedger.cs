using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using static ReviewLoop.Checkpoint;

namespace ReviewLoop;

internal static class FindingLedger
{
    internal static string Id(params string[] fields) => "F-" + Hash(string.Join("\n", fields.Select(f =>
        Regex.Replace(f.Replace('\\', '/').Trim().ToLowerInvariant(), @"\s+", " "))))[..20];

    internal static JsonObject Load(string path, string? repo = null)
    {
        if (!File.Exists(path))
        {
            if (string.IsNullOrEmpty(repo)) throw new InvalidDataException("A missing ledger requires a repository.");
            return Node(new { SchemaVersion = "2.0", Revision = 0, RepoPath = repo, Findings = new JsonArray() }).AsObject();
        }
        var ledger = Runs.Read(path).AsObject();
        if (repo != null && !Runs.Same(repo, ledger.Text("RepoPath"))) throw new InvalidDataException("Ledger belongs to another repository.");
        if (ledger.Text("SchemaVersion") == "1.0")
        {
            foreach (var item in ledger.Rows("Findings"))
            {
                item["Relations"] ??= new JsonArray();
                item["IdentityHistory"] ??= Node(new[] { item.Pick("Id", "Title", "Description", "LastSeenHead") });
                item["LastBlockedHead"] ??= "";
            }
            ledger["SchemaVersion"] = "2.0";
        }
        Validate(ledger);
        return ledger;
    }

    internal static void Validate(JsonObject ledger)
    {
        if (ledger.Text("SchemaVersion") != "2.0") throw new InvalidDataException("Unsupported ledger version.");
        HashSet<string> ids = [];
        foreach (var f in ledger.Rows("Findings"))
            if (f.Text("Id") == "" || !ids.Add(f.Text("Id")) || f.Text("Status") == "resolved" && f["Verification"] == null)
                throw new InvalidDataException("A finding needs a unique ID and a verified resolution.");
    }

    internal static string Add(JsonObject ledger, string title, string description, string source, string runId, int cycle,
        string head, string review, string[] paths)
    {
        string id = Id(title, description, "");
        var findings = ledger.Array("Findings");
        var old = ledger.Rows("Findings").SingleOrDefault(f => f.Text("Id") == id);
        var item = Node(new
        {
            Id = id,
            Title = title,
            Description = description,
            Status = "open",
            Source = source,
            RunId = runId,
            ReviewCycle = cycle,
            Head = head,
            LastSeenHead = head,
            LastSeenReview = review,
            FixPaths = paths,
            RecurrenceCount = old == null ? 0 : old.Number("RecurrenceCount") + 1,
            VerifiedRecurrenceCount = (old?.Number("VerifiedRecurrenceCount") ?? 0) + (old.Text("Status") == "resolved" ? 1 : 0)
        }).AsObject();
        item["IdentityHistory"] = old?["IdentityHistory"]?.DeepClone() ?? new JsonArray();
        item.Array("IdentityHistory").Add(Node(new { SeenAt = Stamp, Review = review, Head = head, Title = title, RunId = runId }));
        if (old == null) findings.Add(item);
        else findings[findings.IndexOf(old)] = item;
        return id;
    }
}
