using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace ReviewLoop;

internal static class Terminal
{
    private sealed record Cursor(int Version, string Run, long Offset, string Anchor);
    static readonly JsonSerializerOptions CursorOptions = new()
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false
    };

    // Bytes, not characters: an incomplete UTF-8 record is left for the next poll.
    internal static void Read(JsonObject result, string root, string run, string? since)
    {
        var path = Path.Combine(root, "terminal.log");
        using var stream = File.Exists(path) ? File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete) : null;
        long end = 0;
        var buffer = new byte[4096];
        for (long position = stream?.Length ?? 0; position > 0;)
        {
            int length = (int)Math.Min(buffer.Length, position);
            position -= length;
            stream!.Position = position;
            stream.ReadExactly(buffer, 0, length);
            var newline = buffer.AsSpan(0, length).LastIndexOf((byte)10);
            if (newline >= 0) { end = position + newline + 1; break; }
        }

        string Anchor(long offset)
        {
            var bytes = new byte[Math.Min(offset, 128)];
            if (offset > 0)
            {
                stream!.Position = offset - bytes.Length;
                stream.ReadExactly(bytes);
            }
            return Checkpoint.Hash(Convert.ToBase64String(bytes));
        }

        long offset = end;
        if (since != null)
        {
            Cursor? saved;
            try { saved = JsonSerializer.Deserialize<Cursor>(Convert.FromBase64String(since), CursorOptions); }
            catch (Exception e) when (e is JsonException or FormatException) { throw new InvalidDataException("Invalid status cursor."); }
            if (saved is not { Version: 1, Offset: >= 0 } || saved.Run != run)
                throw new InvalidDataException("Invalid cursor or different run.");
            if (saved.Offset > end || saved.Anchor != Anchor(saved.Offset))
                throw new InvalidDataException("Terminal log reset or replaced. Request fresh status.");
            offset = saved.Offset;
            var lines = new List<string>();
            using var record = new MemoryStream();
            if (stream != null) stream.Position = offset;
            var utf8 = new UTF8Encoding(false, true);
            while (stream != null && stream.Position < end && lines.Count < 50)
            {
                var b = stream.ReadByte();
                if (b < 0) throw new EndOfStreamException("Terminal log changed.");
                if (b != 10) { record.WriteByte((byte)b); continue; }
                lines.Add(Checkpoint.Plain(utf8.GetString(record.ToArray()).TrimEnd('\r').TrimStart('\ufeff')));
                record.SetLength(0);
                offset = stream.Position;
            }
            result["Changes"] = Checkpoint.Node(new { Lines = lines, HasMore = offset < end });
        }
        result["Cursor"] = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new Cursor(1, run, offset, Anchor(offset))));
    }
}
