using Xunit;

namespace ReviewLoop.Tests;

public sealed class TransportTerminal : IDisposable
{
    readonly DirectoryInfo root = Directory.CreateTempSubdirectory("reviewloop-terminal-");
    readonly StringWriter output = new();
    string Log => File.ReadAllText(Path.Join(root.FullName, "terminal.log"));

    [Fact]
    public void RepeatedCtrlCLeavesOneDurableRecordEvenWhenJsonSuppressesConsoleOutput()
    {
        using var renderer = new ConsoleRenderer(root.FullName, false, "never", output);
        Parallel.For(0, 8, _ => renderer.Interrupt());
        var line = Assert.Single(Log.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        Assert.Contains("Review Loop interrupted by Ctrl+C; checkpoint preserved.", line);
        Assert.True(DateTimeOffset.TryParse(line.Split(' ')[0], out _));
        Assert.Empty(output.ToString());
    }

    [Fact]
    public async Task JsonModeKeepsOperatorDeliveryInTranscriptAfterRequestLeavesStatus()
    {
        using var fixture = new Fixture();
        fixture.Queue(new { result = "No findings.", signalPath = fixture.Test, waitForPath = fixture.Signal });
        var running = fixture.Cli(0, [.. fixture.Options, "--json"]);
        try
        {
            await Fixture.Wait(fixture.Test, running);
            var list = System.Text.Json.Nodes.JsonNode.Parse(await fixture.Cli(0, "list"))!.AsArray();
            var id = Assert.Single(list)!["id"]!.ToString();
            await fixture.Cli(0, "message", id, "Architect", "CONFIRM_EXPORT");
        }
        finally
        {
            File.WriteAllText(fixture.Signal, "continue");
            await running;
        }
        var result = System.Text.Json.Nodes.JsonNode.Parse(await running)!;
        Assert.Equal("completed", result["Status"]!.ToString());
        var lines = File.ReadAllLines(Path.Join(result["RunRoot"]!.ToString(), "terminal.log"));
        Assert.Contains(lines, line => line.Contains("CONFIRM_EXPORT") && line.Contains("delivered"));
    }

    [Fact]
    public void ConsecutiveHeartbeatsOverwriteOneLineAndArePreservedInTranscript()
    {
        using var renderer = new ConsoleRenderer(root.FullName, true, "never", output);
        renderer.Write("Reviewer running for 00:30 · review active · last activity 00:15 ago");
        renderer.Write("Reviewer running for 01:00 · review active · last activity 00:45 ago");
        Assert.DoesNotContain("\n", output.ToString());
        renderer.Write("Reviewer completed · 01:01");
        var rendered = output.ToString().Replace(Environment.NewLine, "\n");
        Assert.StartsWith("\r[..] Reviewer running for 00:30", rendered);
        Assert.Contains("ago\r[..] Reviewer running for 01:00", rendered);
        Assert.EndsWith("ago\n[OK] Reviewer completed · 01:01\n", rendered);
        var lines = Log.ReplaceLineEndings("\n").Split('\n', StringSplitOptions.RemoveEmptyEntries);
        Assert.Collection(lines,
            line => Assert.Contains("Reviewer running for 00:30", line),
            line => Assert.Contains("Reviewer running for 01:00", line),
            line => Assert.Contains("Reviewer completed", line));
    }

    [Theory]
    [InlineData(30, "00:30")]
    [InlineData(59.99, "00:59")]
    [InlineData(90, "01:30")]
    [InlineData(3599.99, "59:59")]
    [InlineData(5405, "01:30:05")]
    [InlineData(90000, "25:00:00")]
    public void ElapsedTimeNeverRoundsUp(double seconds, string expected) =>
        Assert.Equal(expected, ConsoleRenderer.Duration(TimeSpan.FromSeconds(seconds)));

    [Theory]
    [InlineData("Ansi", true)]
    [InlineData("Always", true)]
    [InlineData("Never", false)]
    public void ColorNeverLeaksIntoRedactedTimestampedLog(string mode, bool ansi)
    {
        using var renderer = new ConsoleRenderer(root.FullName, true, mode, output);
        renderer.Write("Reviewer completed · 01:00 · \u001b[33mpassed\u001b[0m\npassword=not-for-log");
        Assert.Equal(ansi, output.ToString().Contains("\u001b[32m"));
        Assert.DoesNotContain("not-for-log", output.ToString());
        Assert.DoesNotContain("not-for-log", Log);
        Assert.DoesNotContain("\u001b", Log, StringComparison.Ordinal);
        Assert.Contains("[OK] Reviewer completed · 01:00 · passed", Log);
        Assert.All(Log.Split('\n', StringSplitOptions.RemoveEmptyEntries),
            line => Assert.True(DateTimeOffset.TryParse(line.Split(' ')[0], out _)));
    }

    public void Dispose()
    {
        output.Dispose();
        Fixture.DeleteTemporaryRoot(root);
    }
}
