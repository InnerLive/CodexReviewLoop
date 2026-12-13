using System.Reflection;
using System.Runtime.CompilerServices;
using Xunit;

namespace ReviewLoop.Tests;

public class ParityTests
{
    static string SourceDirectory([CallerFilePath] string file = "") => Path.GetDirectoryName(file)!;

    [Fact]
    public void EveryHistoricalCaseHasAnExecutableTest()
    {
        var methods = typeof(ParityTests).Assembly.GetTypes()
            .SelectMany(t => t.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly))
            .Where(m => m.GetCustomAttribute<FactAttribute>() != null)
            .Select(m => m.Name).ToHashSet(StringComparer.Ordinal);
        var ids = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var file in Directory.EnumerateFiles(SourceDirectory(), "*.map"))
            foreach (var line in File.ReadLines(file))
            {
                var fields = line.Split(' ');
                Assert.Equal(2, fields.Length);
                Assert.True(ids.Add(fields[0]), "Duplicate reference: " + fields[0]);
                Assert.True(methods.Contains(fields[1]), "Missing C# test for " + line);
            }
        // Sorted IDs of all 446 Pester declarations and six installer
        // cases in 5246aaa. Renumbering also loses traceability.
        Assert.Equal(452, ids.Count);
        Assert.Equal("356c97965217fcfd53368cb7fe075ca0c52f066660cb19a89407eafb415b6cb3", Checkpoint.Hash(string.Join(",", ids)));
    }
}
