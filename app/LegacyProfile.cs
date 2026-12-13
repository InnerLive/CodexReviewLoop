using System.Collections;
using System.Globalization;
using System.Text;

namespace ReviewLoop;

// Only the literal data emitted by legacy profiles is accepted. Never evaluate
// PowerShell expressions, resolve variables, invoke a command or load a module.
internal sealed class LegacyProfile(string text)
{
    int offset;
    char Current => offset < text.Length ? text[offset] : '\0';
    InvalidDataException Error(string reason) => new($"Invalid PSD1 profile at offset {offset}: {reason}");

    internal static Hashtable Read(string path)
    {
        var reader = new LegacyProfile(File.ReadAllText(path, new UTF8Encoding(false, true)));
        reader.Skip();
        if (!reader.Take("@{")) throw reader.Error("Expected a literal profile table.");
        var result = reader.Table(0);
        reader.Skip();
        if (!reader.AtEnd) throw reader.Error("Unexpected data after the profile.");
        return result;
    }

    bool AtEnd => offset == text.Length;

    bool Take(string token)
    {
        if (!text.AsSpan(offset).StartsWith(token, StringComparison.Ordinal)) return false;
        offset += token.Length;
        return true;
    }

    // Newlines separate entries both in tables and in arrays.
    bool Skip()
    {
        bool line = false;
        while (offset < text.Length)
        {
            if (Take("<#"))
            {
                var end = text.IndexOf("#>", offset, StringComparison.Ordinal);
                if (end < 0) throw Error("Unterminated comment.");
                offset = end + 2;
            }
            else if (Current == '#')
                while (offset < text.Length && Current is not ('\n' or '\r')) offset++;
            else if (char.IsWhiteSpace(Current))
            {
                line |= Current is '\n' or '\r';
                offset++;
            }
            else break;
        }
        return line;
    }

    Hashtable Table(int depth)
    {
        var table = new Hashtable(StringComparer.OrdinalIgnoreCase);
        Skip();
        while (!Take("}"))
        {
            var key = Current is '\'' or '"' ? Quoted() : Token();
            if (key.Length == 0 || table.ContainsKey(key)) throw Error("Empty or duplicate key.");
            Skip();
            if (!Take("=")) throw Error("Expected '='.");
            Skip();
            var value = Value(depth + 1);
            bool line = Skip();
            if (Current == ',')
            {
                // A comma expression outside @() is also a literal array.
                List<object> list = [value];
                while (Take(","))
                {
                    Skip();
                    list.Add(Value(depth + 1));
                    line = Skip();
                }
                value = list.ToArray();
            }
            table.Add(key, value);
            if (Current != '}' && !Take(";") && !line) throw Error("Expected a table separator.");
            Skip();
        }
        return table;
    }

    object Value(int depth)
    {
        if (depth > 32) throw Error("Profile is nested too deeply.");
        if (Take("@{")) return Table(depth);
        if (Take("@("))
        {
            List<object> list = [];
            Skip();
            while (!Take(")"))
            {
                list.Add(Value(depth + 1));
                bool line = Skip();
                if (Take(","))
                {
                    Skip();
                    if (Current == ')') throw Error("Trailing comma in array.");
                }
                else if (Current != ')' && !Take(";") && !line) throw Error("Expected an array separator.");
                Skip();
            }
            return list.ToArray();
        }
        if (Current is '\'' or '"') return Quoted();
        if (Take("@'")) return HereString('\'');
        if (Take("@\"")) return HereString('"');
        if (Take("$"))
        {
            var constant = Token();
            if (bool.TryParse(constant, out var value)) return value;
            throw Error("Only literal booleans are allowed after '$'.");
        }
        int start = offset;
        if (Current is '+' or '-') offset++;
        while (char.IsAsciiDigit(Current)) offset++;
        if (long.TryParse(text.AsSpan(start, offset - start), NumberStyles.AllowLeadingSign,
                CultureInfo.InvariantCulture, out long number)) return number;
        throw Error("Expected a literal string, integer, boolean, array or table.");
    }

    string Token()
    {
        int start = offset;
        while (char.IsAsciiLetterOrDigit(Current) || Current == '_') offset++;
        return text[start..offset];
    }

    string Quoted()
    {
        var quote = text[offset++];
        var result = new StringBuilder();
        while (offset < text.Length)
        {
            char c = text[offset++];
            if (c == quote)
            {
                if (Current != quote) return result.ToString();
                offset++;
            }
            result.Append(quote == '"' ? Escaped(c) : c);
        }
        throw Error("Unterminated string.");
    }

    string HereString(char quote)
    {
        while (Current is ' ' or '\t') offset++;
        if (!(Take("\r\n") || Take("\n"))) throw Error("A here-string must start on a new line.");
        var result = new StringBuilder();
        while (offset < text.Length)
        {
            if (text[offset - 1] == '\n' && Take(quote + "@"))
            {
                if (result.Length > 0 && result[^1] == '\n')
                {
                    result.Length--;
                    if (result.Length > 0 && result[^1] == '\r') result.Length--;
                }
                return result.ToString();
            }
            var c = text[offset++];
            result.Append(quote == '"' ? Escaped(c) : c);
        }
        throw Error("Unterminated here-string.");
    }

    char Escaped(char c)
    {
        if (c == '$' && (char.IsLetterOrDigit(Current) || Current is '(' or '{' or '_' or '?' or '^' or '$' or ':'))
            throw Error("String interpolation is unsupported. Use a single-quoted literal.");
        if (c != (char)96) return c;
        if (offset >= text.Length) throw Error("Unterminated escape sequence.");
        return text[offset++] switch
        {
            '0' => '\0',
            'a' => '\a',
            'b' => '\b',
            'e' => '\u001b',
            'f' => '\f',
            'n' => '\n',
            'r' => '\r',
            't' => '\t',
            'v' => '\v',
            'u' => throw Error("Use literal Unicode characters."),
            var literal => literal
        };
    }
}
