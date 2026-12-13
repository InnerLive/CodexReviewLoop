using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json.Nodes;

namespace ReviewLoop;

// One isolated PowerShell SDK runspace per invocation. Use object parameters,
// never interpolate user text into scripts. All model traffic stays in Cli.ps1.
internal sealed class Engine : IDisposable
{
    readonly Runspace space = RunspaceFactory.CreateRunspace();
    readonly bool monitor;

    internal Engine(RunSession? session = null, bool monitor = false)
    {
        this.monitor = monitor;
        space.Open();
        space.SessionStateProxy.SetVariable("ReviewLoopSession", session);
        space.SessionStateProxy.SetVariable("ErrorActionPreference", ActionPreference.Stop);
        space.SessionStateProxy.SetVariable("ProgressPreference", ActionPreference.SilentlyContinue);
        Invoke(p => p.AddCommand("Import-Module").AddParameter("Name",
            Path.Combine(AppContext.BaseDirectory, "CodexReviewLoop.psd1")));
    }

    PSObject? Invoke(Action<PowerShell> bind)
    {
        using var ps = PowerShell.Create();
        ps.Runspace = space;
        if (monitor) ps.Streams.Information.DataAdded += (_, e) =>
        {
            var data = ps.Streams.Information[e.Index].MessageData;
            if (data is HostInformationMessage host && host.NoNewLine == true) Console.Write(host.Message);
            else Console.WriteLine(data);
        };
        bind(ps);
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; ps.BeginStop(null, null); };
        if (monitor) Console.CancelKeyPress += handler;
        try
        {
            var output = ps.Invoke();
            if (ps.HadErrors && ps.Streams.Error.Count != 0)
                throw new InvalidOperationException(ps.Streams.Error[0].ToString());
            return output.LastOrDefault();
        }
        finally { if (monitor) Console.CancelKeyPress -= handler; }
    }

    internal object DataFile(string path) => Invoke(p => p.AddCommand("Import-PowerShellDataFile")
        .AddParameter("LiteralPath", path))!.BaseObject;

    internal void Validate(string path) => Invoke(p => p.AddScript("""
        param($path)
        & (Get-Module CodexReviewLoop) {
            param($path)
            Assert-ReviewLoopConfigValues -Config (Import-ReviewLoopConfig -ConfigPath $path)
        } $path
        """).AddArgument(path));

    internal string Root(string repo) => Invoke(p => p.AddScript("""
        param($repo)
        & (Get-Module CodexReviewLoop) { param($repo) Get-ReviewLoopRepositoryRoot $repo } $repo
        """).AddArgument(Path.GetFullPath(repo)))!.ToString();

    internal JsonNode Call(string command, IDictionary options)
    {
        var result = Invoke(p => p.AddCommand(command).AddParameters(options)
            .AddCommand("ConvertTo-Json").AddParameter("Depth", 90).AddParameter("Compress"))!;
        return JsonNode.Parse(result.ToString())!;
    }

    internal JsonNode Status(Run run, string? cursor = null)
    {
        var options = new Hashtable { ["RunRoot"] = run.Root };
        if (cursor != null) options["Since"] = cursor;
        return Call("Get-ReviewLoopOperatorStatus", options);
    }

    internal JsonNode Publish(Run run, Intervention input, bool user)
    {
        var options = new Hashtable { ["RunRoot"] = run.Root, ["Message"] = input.Message };
        if (input.RequestId != null) options["Id"] = Guid.Parse(input.RequestId).ToString();
        switch (input.Action)
        {
            case "pause":
                options["PauseAt"] = input.Target;
                if (user) options["UserPause"] = true;
                break;
            case "message":
                options["To"] = input.Target;
                if (input.Required) options["RequireDelivery"] = true;
                break;
            case "reassess": options["ReassessArchitect"] = true; break;
            case "critic": options["RequestCritic"] = true; break;
            default: throw new ArgumentException("Unknown intervention.");
        }
        return Call("Send-ReviewLoopOperatorMessage", options);
    }

    public void Dispose() => space.Dispose();
}

internal record Intervention(string Action, string Message, string? Target = null, bool Required = false, string? RequestId = null);
