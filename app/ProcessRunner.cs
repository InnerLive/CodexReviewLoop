using System.ComponentModel;
using System.Diagnostics;
using System.Text;

namespace ReviewLoop;

internal sealed record ProcessResult(int ExitCode, string Stdout, string Stderr, DateTimeOffset StartedAt,
    DateTimeOffset FinishedAt, bool TimedOut, string TimeoutMessage, bool InputWriteFailed,
    string InputWriteFailureReason)
{
    internal TimeSpan Duration => FinishedAt - StartedAt;
}

// Drain both pipes independently while writing the prompt. Dispatch observations
// on the caller's thread, so checkpoint callbacks never race a later event.
internal static class ProcessRunner
{
    internal static void CheckCommandLine(ProcessStartInfo info)
    {
        if (!OperatingSystem.IsWindows()) return;
        // Match ProcessStartInfo.ArgumentList quoting and include the trailing NUL.
        var length = info.FileName.Trim('"').Length + 3;
        foreach (var arg in info.ArgumentList)
        {
            length += 1 + arg.Length;
            if (arg.Length != 0 && !arg.Any(c => char.IsWhiteSpace(c) || c == '"')) continue;
            length += 2;
            var slashes = 0;
            foreach (var c in arg)
            {
                if (c == '"') length += slashes + 1;
                slashes = c == '\\' ? slashes + 1 : 0;
            }
            length += slashes;
        }
        if (info.Arguments.Length != 0) length += 1 + info.Arguments.Length;
        if (length > 32767)
            throw new InvalidOperationException($"Process command line has {length} UTF-16 characters including executable, Windows quoting and final NUL; maximum is 32767. Use concise instructions and equivalent short paths. Process was not started.");
    }

    internal static void Configure(ProcessStartInfo info)
    {
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardInput = info.RedirectStandardOutput = info.RedirectStandardError = true;
        info.StandardInputEncoding = info.StandardOutputEncoding = info.StandardErrorEncoding = new UTF8Encoding(false);
        CheckCommandLine(info);
    }

    internal static ProcessResult Run(ProcessStartInfo info, string stdoutPath, string stderrPath,
        long inactivityTimeoutSeconds, CancellationToken token = default, Action<string>? status = null,
        long absoluteTimeoutSeconds = 0, string displayName = "Process", int heartbeatSeconds = 30,
        string outputMode = "compact", string? input = null, ProcessEvents? events = null, bool append = false)
    {
        token.ThrowIfCancellationRequested();
        Configure(info);
        using var output = new PipeLog(stdoutPath, append);
        using var error = new PipeLog(stderrPath, append);
        if (append) error.Write($"--- new attempt {DateTimeOffset.UtcNow:O} ---");
        var started = DateTimeOffset.UtcNow;
        using var process = Process.Start(info) ?? throw new InvalidOperationException($"{displayName} could not be started.");
        try
        {
            var clock = Stopwatch.StartNew();
            var idle = Stopwatch.StartNew();
            var nextHeartbeat = heartbeatSeconds;
            var timeout = "";
            var inputError = "";
            var stdout = new Reader(process.StandardOutput);
            var stderr = new Reader(process.StandardError);
            Task? write = WriteInput(process.StandardInput, input);
            while (!stdout.Done || !stderr.Done || !process.HasExited || write != null)
            {
                token.ThrowIfCancellationRequested();
                var received = stdout.Read(line => output.Write(events?.Output(line) ?? Safe.Text(line)));
                received |= stderr.Read(line =>
                {
                    var safe = ProcessEvents.Redact(line);
                    events?.Error(safe);
                    error.Write(safe);
                    if (outputMode == "detailed") status?.Invoke(safe);
                });
                if (received) idle.Restart();
                if (write is { IsCompleted: true })
                {
                    try { write.GetAwaiter().GetResult(); }
                    catch (IOException e) { inputError = Safe.Text(e.Message); error.Write(inputError); }
                    write = null;
                }
                var elapsed = (long)clock.Elapsed.TotalSeconds;
                var quiet = (long)idle.Elapsed.TotalSeconds;
                if ((inactivityTimeoutSeconds > 0 && quiet >= inactivityTimeoutSeconds) ||
                    (absoluteTimeoutSeconds > 0 && elapsed >= absoluteTimeoutSeconds))
                {
                    var why = inactivityTimeoutSeconds > 0 && quiet >= inactivityTimeoutSeconds
                        ? $"was inactive for {quiet}s" : $"exceeded its {absoluteTimeoutSeconds}s technical time limit";
                    timeout = Safe.Text($"{displayName} {why} after {elapsed}s total; stopping its process tree. Logs: '{stdoutPath}', '{stderrPath}'.");
                    error.Write(timeout);
                    status?.Invoke(timeout);
                    Stop(process);
                    break;
                }
                if (heartbeatSeconds > 0 && elapsed >= nextHeartbeat)
                {
                    status?.Invoke($"{displayName} running for {ConsoleRenderer.Duration(clock.Elapsed)} · {events?.Activity ?? "process active"} · last activity {ConsoleRenderer.Duration(idle.Elapsed)} ago");
                    nextHeartbeat = checked((int)Math.Min(int.MaxValue, elapsed + heartbeatSeconds));
                }
                if (!received) token.WaitHandle.WaitOne(20);
            }
            return new(timeout.Length == 0 ? process.ExitCode : 124, output.Tail, error.Tail, started,
                DateTimeOffset.UtcNow, timeout.Length > 0, timeout, inputError.Length > 0, inputError);
        }
        catch (Exception e)
        {
            error.Write(Safe.Text(e.Message));
            throw;
        }
        finally { Stop(process); }
    }

    static async Task WriteInput(StreamWriter writer, string? input)
    {
        await using (writer)
            if (input != null) await writer.WriteAsync(input).ConfigureAwait(false);
    }

    internal static void Stop(Process process)
    {
        for (int attempt = 0; attempt < 3 && !process.HasExited; attempt++)
        {
            try
            {
                process.Kill(entireProcessTree: true);
                if (process.WaitForExit(2000)) return;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or AggregateException)
            {
                if (!process.HasExited && attempt == 2) throw;
            }
            Thread.Sleep(50);
        }
        if (!process.HasExited) throw new InvalidOperationException("The owned process tree could not be stopped.");
    }

    // Treat partial lines as activity without flushing unredacted fragments.
    private sealed class Reader
    {
        readonly StreamReader source;
        readonly char[] buffer = new char[16384];
        readonly StringBuilder line = new();
        Task<int>? pending;
        bool afterCr;
        internal bool Done => pending == null;

        internal Reader(StreamReader source)
        {
            this.source = source;
            pending = source.ReadAsync(buffer, 0, buffer.Length);
        }

        internal bool Read(Action<string> consume)
        {
            if (pending is not { IsCompleted: true }) return false;
            var count = pending.GetAwaiter().GetResult();
            if (count == 0)
            {
                if (line.Length > 0) consume(line.ToString());
                pending = null;
                return false;
            }
            for (int i = 0; i < count; i++)
            {
                var c = buffer[i];
                if (c is not ('\r' or '\n')) line.Append(c);
                else if (c != '\n' || !afterCr)
                {
                    consume(line.ToString());
                    line.Clear();
                }
                afterCr = c == '\r';
            }
            pending = source.ReadAsync(buffer, 0, buffer.Length);
            return true;
        }
    }

    private sealed class PipeLog : IDisposable
    {
        readonly StreamWriter? writer;
        readonly Queue<string> lines = new();
        int length;
        internal string Tail => string.Join(Environment.NewLine, lines);

        internal PipeLog(string path, bool append)
        {
            if (path.Length == 0) return;
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            writer = new StreamWriter(new FileStream(path, append ? FileMode.Append : FileMode.Create,
                FileAccess.Write, FileShare.ReadWrite), new UTF8Encoding(false))
            { AutoFlush = true };
        }

        internal void Write(string line)
        {
            writer?.WriteLine(line);
            int budget = 65536 - Environment.NewLine.Length;
            if (line.Length > budget) line = line[^budget..];
            lines.Enqueue(line);
            length += line.Length + Environment.NewLine.Length;
            while (lines.Count > 256 || length > 65536)
                length -= lines.Dequeue().Length + Environment.NewLine.Length;
        }

        public void Dispose() => writer?.Dispose();
    }
}
