using System.Globalization;
using System.Text;

namespace ReviewLoop;

// Role output, mailbox observations and Ctrl+C arrive on different threads.
// Serialize complete records so a status cursor never sees interleaved writes.
internal sealed class ConsoleRenderer(string root, bool echo, string colorMode, TextWriter? output = null) : IDisposable
{
    readonly Lock gate = new();
    readonly string mode = colorMode.ToLowerInvariant();
    readonly TextWriter writer = output ?? Console.Out;
    bool interrupted, closed;
    int inlineWidth;

    internal static string Duration(TimeSpan elapsed) => elapsed.TotalHours >= 1
        ? string.Create(CultureInfo.InvariantCulture, $"{(long)elapsed.TotalHours:00}:{elapsed.Minutes:00}:{elapsed.Seconds:00}")
        : string.Create(CultureInfo.InvariantCulture, $"{elapsed.Minutes:00}:{elapsed.Seconds:00}");

    static (string Prefix, ConsoleColor Color, int Ansi) Style(string message, bool heartbeat)
    {
        if (heartbeat || message.Contains(" · attempt ")) return ("[..]", ConsoleColor.Cyan, 36);
        if (message.StartsWith("failed ·") || message.Contains(" failed (")) return ("[X]", ConsoleColor.Red, 31);
        if (message.StartsWith("paused ·") || message.StartsWith("limit_reached ·") || message.Contains("retrying in ") ||
            message.Contains("dropped ") || message.Contains("was inactive for ")) return ("[!]", ConsoleColor.Yellow, 33);
        if (message.StartsWith("completed ·") || message.Contains(" completed ·") || message.StartsWith("Commit ") ||
            message.StartsWith("Clean pass ")) return ("[OK]", ConsoleColor.Green, 32);
        if (message.StartsWith("Native review ") || message.StartsWith("Codex review ")) return ("[REVIEW]", ConsoleColor.Magenta, 35);
        if (message.StartsWith("Architect")) return ("[ARCH]", ConsoleColor.Cyan, 36);
        return ("[i]", ConsoleColor.Gray, 37);
    }

    void Record(string line, bool durable = false)
    {
        using var file = new FileStream(Path.Combine(root, "terminal.log"), FileMode.Append, FileAccess.Write,
            FileShare.ReadWrite | FileShare.Delete);
        using var log = new StreamWriter(file, new UTF8Encoding(false), leaveOpen: true);
        foreach (var part in line.ReplaceLineEndings("\n").Split('\n'))
            log.WriteLine($"{Checkpoint.Stamp} {part}");
        log.Flush();
        if (durable) file.Flush(true);
    }

    internal void Interrupt()
    {
        lock (gate)
        {
            if (interrupted || closed) return;
            interrupted = true;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                try
                {
                    Record("[!] Review Loop interrupted by Ctrl+C; checkpoint preserved.", durable: true);
                    return;
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                {
                    // A locked log must never prevent stopping the process tree.
                    if (attempt < 2) Thread.Sleep(20);
                }
            }
        }
    }

    internal void Write(string message)
    {
        lock (gate)
        {
            if (closed) return;
            var text = Checkpoint.Plain(message);
            bool heartbeat = text.Contains(" running for ") && text.Contains(" · last activity ");
            var style = Style(text, heartbeat);
            var line = $"{style.Prefix} {text}";
            Record(line);
            if (!echo) return;
            if (heartbeat)
            {
                int width = output == null && !Console.IsOutputRedirected ? Math.Max(30, Console.WindowWidth - 1) : 120;
                if (line.Length > width) line = line[..(width - 1)] + "…";
                int length = line.Length;
                line = "\r" + line.PadRight(Math.Max(length, inlineWidth));
                inlineWidth = length;
            }
            else FinishLine();
            bool ansi = mode is "always" or "ansi" || mode == "auto" && !Console.IsOutputRedirected &&
                string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NO_COLOR")) && Environment.GetEnvironmentVariable("TERM") != "dumb";
            if (ansi) writer.Write($"\u001b[{style.Ansi}m{line}\u001b[0m");
            else if (mode == "host" && !Console.IsOutputRedirected)
            {
                var old = Console.ForegroundColor;
                try { Console.ForegroundColor = style.Color; writer.Write(line); }
                finally { Console.ForegroundColor = old; }
            }
            else writer.Write(line);
            if (!heartbeat) writer.WriteLine();
        }
    }

    void FinishLine()
    {
        if (inlineWidth > 0) writer.WriteLine();
        inlineWidth = 0;
    }

    public void Dispose()
    {
        lock (gate)
        {
            FinishLine();
            closed = true;
        }
    }
}
