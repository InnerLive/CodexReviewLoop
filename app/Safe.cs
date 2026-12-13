using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ReviewLoop;

internal static class Safe
{
    static readonly Regex Credentials = new(
        """(?i)\bBearer\s+[A-Za-z0-9._~+/=-]+|\bsk-[A-Za-z0-9_-]{12,}|\b(?:access[_-]?token|refresh[_-]?token|id[_-]?token|authorization|api[_-]?key|client[_-]?secret|secret|password)["']?\s*[:=]\s*(?:"(?:\\.|[^"\\])*(?:"|$)|'(?:\\.|[^'\\])*(?:'|$)|(?:Bearer\s+|Basic\s+)?[^\s,;"'{}\[\]]+)""",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    static readonly Regex Private = new("(?i)reasoning|chain.of.thought|password|secret|authorization|api.key|access.token|refresh.token|id.token");
    internal static string Text(string value) => Credentials.Replace(value, "[redacted]");

    internal static void Clean(JsonNode node)
    {
        if (node is JsonObject obj)
        {
            foreach (var pair in obj.ToArray())
            {
                if (Private.IsMatch(pair.Key)) obj.Remove(pair.Key);
                else if (pair.Value is { } item) Clean(item);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var item in array.ToArray()) if (item != null) Clean(item);
        }
        else if (node is JsonValue value && value.TryGetValue<string>(out var s))
        {
            var clean = Text(s);
            if (clean != s) node.ReplaceWith(clean);
        }
    }
}
