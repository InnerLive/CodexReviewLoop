using System;
using System.Diagnostics;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;

namespace ReviewLoop;

public sealed record GitResult(int ExitCode, string Stdout, string Stderr)
{
    public string[] Lines { get; } = Stdout.Length == 0
        ? Array.Empty<string>() : Regex.Split(Stdout.TrimEnd('\r', '\n'), @"\r?\n");
    public string[] Output => Stderr.Length == 0 ? Lines : Lines.Append(Stderr.TrimEnd('\r', '\n')).ToArray();
}

public sealed class GitClient(string executable, Action<ProcessStartInfo> checkCommandLine)
{
    public GitResult Run(string[] arguments, string input = "")
    {
        var start = new ProcessStartInfo(executable)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        // Git paths supplied by the loop are data, including brackets and glob characters.
        start.Environment["GIT_LITERAL_PATHSPECS"] = "1";
        foreach (var argument in arguments) start.ArgumentList.Add(argument);
        checkCommandLine(start);

        using var process = Process.Start(start) ?? throw new InvalidOperationException("Git could not start.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        // Never inherit a background job's remoting input pipe.
        using (var stdin = process.StandardInput) stdin.Write(input);
        process.WaitForExit();
        return new GitResult(process.ExitCode, stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult());
    }
}
