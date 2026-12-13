using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace ReviewLoop;

internal static class Checkpoint
{
    internal static string Text(this JsonNode? node, string key) => node?[key]?.ToString() ?? "";
    internal static int Number(this JsonNode node, string key) => (int?)node[key] ?? 0;
    internal static bool Flag(this JsonNode? node, string key) => (bool?)node?[key] ?? false;
    internal static JsonObject Object(this JsonNode node, string key) =>
        node[key] as JsonObject ?? throw new InvalidDataException($"Missing object: {key}");
    internal static JsonArray Array(this JsonNode node, string key) =>
        node[key] as JsonArray ?? throw new InvalidDataException($"Missing array: {key}");
    internal static IEnumerable<JsonObject> Rows(this JsonNode node, string key) =>
        node.Array(key).Select(n => n?.AsObject() ?? throw new InvalidDataException($"Invalid row in {key}."));
    internal static string[] Strings(this JsonNode node, string key) => node.Array(key).Select(n => n!.GetValue<string>()).ToArray();
    internal static JsonObject Pick(this JsonNode node, params string[] keys) =>
        new(keys.Where(k => node[k] != null).Select(k => KeyValuePair.Create(k, node[k]?.DeepClone())));
    internal static string Stamp => DateTimeOffset.UtcNow.ToString("O");
    internal static DateTimeOffset ReadStamp(string timestamp) =>
        DateTimeOffset.Parse(timestamp, System.Globalization.CultureInfo.InvariantCulture);
    internal static string Hash(string value) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(value)));
    internal static readonly JsonSerializerOptions Options = new() { MaxDepth = 100 };
    internal static JsonNode Node(object value) => JsonSerializer.SerializeToNode(value, Options)!;
    internal static void Write(string path, JsonNode value, bool replace = true)
    {
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(file, value, Options);
                file.Flush(true);
            }
            File.Move(temp, path, replace);
        }
        finally { File.Delete(temp); }
    }

    internal static string Plain(string text) => Safe.Text(Regex.Replace(text, @"\x1B(?:\[[0-?]*[ -/]*[@-~]|\][^\a]*(?:\a|\x1B\\))", ""));
}
