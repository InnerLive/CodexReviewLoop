using System.Collections;
using System.Management.Automation;
using System.Management.Automation.Runspaces;
using System.Text.Json.Nodes;

namespace ReviewLoop;

// One isolated PowerShell SDK runspace per invocation. Use object parameters,
// never interpolate user text into scripts. All model traffic stays in Cli.ps1.
internal sealed class Engine : IDisposable
{
    readonly Runspace space;
    readonly bool monitor;
    readonly bool worker;

    internal Engine(RunSession? session = null, bool monitor = false)
    {
        this.monitor = monitor;
        worker = session != null;
        var initial = InitialSessionState.CreateDefault();
        // Local package scripts must work on a fresh Windows host. Do not
        // change persistent machine/user settings or trust remote scripts.
        if (OperatingSystem.IsWindows())
            initial.ExecutionPolicy = Microsoft.PowerShell.ExecutionPolicy.RemoteSigned;
        space = RunspaceFactory.CreateRunspace(initial);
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
            if (data is not HostInformationMessage host) { Console.WriteLine(data); return; }
            var previous = Console.ForegroundColor;
            bool color = !Console.IsOutputRedirected && host.ForegroundColor.HasValue;
            try
            {
                if (color) Console.ForegroundColor = host.ForegroundColor!.Value;
                if (host.NoNewLine == true) Console.Write(host.Message);
                else Console.WriteLine(host.Message);
            }
            finally { if (color) Console.ForegroundColor = previous; }
        };
        bind(ps);
        ConsoleCancelEventHandler handler = (_, e) => { e.Cancel = true; ps.BeginStop(null, null); };
        if (worker) Console.CancelKeyPress += handler;
        try
        {
            var output = ps.Invoke();
            if (ps.HadErrors && ps.Streams.Error.Count != 0)
                throw new InvalidOperationException(ps.Streams.Error[0].ToString());
            return output.LastOrDefault();
        }
        finally { if (worker) Console.CancelKeyPress -= handler; }
    }

    internal void Install(bool agreements, string? path)
    {
        if (!agreements && path == null && Profiles.LegacyRoot() is { Length: > 0 } previous)
        {
            Directory.CreateDirectory(Runs.Home);
            File.WriteAllText(Path.Combine(Runs.Home, "legacy-root.txt"), previous);
        }
        Invoke(p =>
        {
            p.AddCommand(Path.Combine(AppContext.BaseDirectory, agreements
                ? "install-working-agreements.ps1" : "install-skills.ps1"));
            if (path != null) p.AddParameter("SkillsPath", path);
            if (!agreements) p.AddParameter("ExecutablePath", Path.Combine(AppContext.BaseDirectory,
                OperatingSystem.IsWindows() ? "reviewloop.exe" : "reviewloop"));
            p.AddCommand("Out-String").AddCommand("Write-Host");
        });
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

    internal string NextProfile(string directory, string name) => Invoke(p => p.AddScript("""
        param($directory, $name)
        & (Get-Module CodexReviewLoop) {
            param($directory, $name)
            Get-ReviewLoopNextProfilePath -ProfilesRoot $directory -RepositoryName $name
        } $directory $name
        """).AddArgument(directory).AddArgument(name))!.ToString();

    internal string FindProfile(string directory, string repo) => Invoke(p => p.AddScript("""
        param($directory, $repo)
        & (Get-Module CodexReviewLoop) {
            param($directory, $repo)
            Find-ReviewLoopProfileByRepository -ProfilesRoot $directory -RepoPath $repo
        } $directory $repo
        """).AddArgument(directory).AddArgument(repo))?.ToString() ?? "";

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

    internal JsonNode Publish(Run run, Intervention input, bool user, bool dashboard = false)
    {
        var options = new Hashtable { ["RunRoot"] = run.Root, ["Message"] = input.Message };
        options["Sender"] = dashboard ? "dashboard" : user ? "cli" : "agent";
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
