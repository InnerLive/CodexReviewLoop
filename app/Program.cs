using System.Collections;
using System.Text;
using System.Text.Json;

namespace ReviewLoop;

internal static class Program
{
    const string Help = """
        reviewloop · unattended branch review via the authenticated Codex CLI

        run --repo PATH [--config FILE.toml] [--new] [--review-base REF]
            [--task-context TEXT] [--reviewer-instructions TEXT] [--codex-path PATH]
            [--speed standard|fast] [--model-tier Auto|Economy|Balanced|Quality]
            [--output-mode compact|balanced|detailed] [--heartbeat-seconds N]
            [--color-mode Host|Ansi|Always|Auto|Never] [--json]
            [--requalify-external-ref-change FILE] [--requalification-dry-run]
        migrate OLD.psd1 NEW.toml [--from-root ORIGINAL_TOOL_DIRECTORY]
        list | status ID [--since CURSOR]
        message ID Reviewer,Architect,Fixer TEXT [--required] [--id GUID]
        reassess ID TEXT [--id GUID] | critic ID TEXT [--id GUID]
        pause ID AfterRole|AfterRound|BeforeCommit|BeforeCompletion TEXT [--agent] [--id GUID]
        resume ID | release ID PAUSE-ID
        ui [--no-browser] | install [--skills-path PATH] | install-agreements

        ReviewLoop uses unattended full access. Only use trusted repositories and profiles.
        A user pause requires explicit permission for that specific release.
        """;

    public static async Task<int> Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        try
        {
            if (args.Length == 0 || args[0] is "--help" or "-h" or "help")
            {
                Console.WriteLine(Help);
                return 0;
            }
            switch (args)
            {
                case ["ui"]: await Dashboard.Serve(true); break;
                case ["ui", "--no-browser"]: await Dashboard.Serve(false); break;
                case ["install"] or ["install-agreements"] or ["install", "--skills-path", _]:
                    Installation.Install(args[0] == "install-agreements", args.Length == 3 ? Path.GetFullPath(args[2]) : null);
                    break;
                case ["run", .. var options]: return Run(options);
                case ["release", var id, var pause]:
                    return Run(Runs.Resume(id, Guid.Parse(pause).ToString()), id, Guid.Parse(pause).ToString());
                case ["resume", var id]: return Run(Runs.Resume(id, null), id);
                case ["list"]: Console.WriteLine(JsonSerializer.Serialize(Runs.List(), Runs.Json)); break;
                case ["migrate", var source, var dest]:
                    Profiles.Import(source, dest, null);
                    break;
                case ["migrate", var source, var dest, "--from-root", var root]:
                    Profiles.Import(source, dest, root);
                    break;
                case ["status", var id]:
                    Console.WriteLine(Operator.ReadStatus(Runs.Get(id)).ToJsonString());
                    break;
                case ["status", var id, "--since", var since]:
                    Console.WriteLine(Operator.ReadStatus(Runs.Get(id), since).ToJsonString());
                    break;
                case ["message" or "pause" or "critic" or "reassess", ..]: Send(args); break;
                default: throw new ArgumentException("Unknown command or invalid arguments. See reviewloop --help.");
            }
            return 0;
        }
        catch (Exception ex)
        {
            string reason = Safe.Text(ex.Message);
            var code = args[0] is "run" or "resume" or "release" ? 2 : 1;
            if (args[0] == "status")
                Console.WriteLine(JsonSerializer.Serialize(new { Error = reason }));
            else if (args.Contains("--json"))
                Console.WriteLine(JsonSerializer.Serialize(new
                {
                    Status = "failed",
                    ExitCode = code,
                    Reason = reason,
                    NextSteps = new[] { "Check the selected repository, profile and reviewloop --help." },
                    RunRoot = "",
                    StatePath = "",
                    LedgerPath = "",
                    ReviewCycles = 0,
                    CleanPasses = 0
                }));
            else Console.Error.WriteLine(reason);
            return code;
        }
    }

    static void Send(string[] args)
    {
        int position = 2;
        string? target = args[0] is "message" or "pause" ? args[position++] : null;
        string text = args[position++];
        string? request = null;
        bool required = false, user = true;
        while (position < args.Length)
        {
            switch (args[position++])
            {
                case "--id": request = args[position++]; break;
                case "--required" when args[0] == "message": required = true; break;
                case "--user" when args[0] == "pause": user = true; break;
                case "--agent" when args[0] == "pause": user = false; break;
                default: throw new ArgumentException("Unsupported intervention option.");
            }
        }
        Console.WriteLine(Operator.Publish(Runs.Get(args[1]), new(args[0], text, target, required, request), user, false));
    }

    static int Run(string[] args, string? id = null, string? pause = null)
    {
        var parameters = new Hashtable();
        List<string> resume = [];
        for (int i = 0; i < args.Length; i++)
        {
            var key = args[i];
            var name = key switch
            {
                "--repo" => "RepoPath",
                "--config" => "ConfigPath",
                "--new" => "NewRun",
                "--review-base" => "ReviewBase",
                "--task-context" => "TaskContext",
                "--reviewer-instructions" => "ReviewerInstructions",
                "--codex-path" => "CodexPath",
                "--speed" => "Speed",
                "--model-tier" => "ModelTier",
                "--output-mode" => "OutputMode",
                "--heartbeat-seconds" => "HeartbeatSeconds",
                "--color-mode" => "ColorMode",
                "--json" => "Json",
                "--requalify-external-ref-change" => "RequalifyExternalRefChange",
                "--requalification-dry-run" => "RequalificationDryRun",
                _ => throw new ArgumentException($"Unknown option {key}.")
            };
            bool flag = name is "NewRun" or "Json" or "RequalificationDryRun";
            if (!flag && i + 1 == args.Length) throw new ArgumentException($"Missing value for {key}.");
            object value = flag ? true : args[++i];
            if (name is "ConfigPath" or "CodexPath") value = Path.GetFullPath((string)value);
            parameters.Add(name, value);
            if (name is "RepoPath" or "ConfigPath" or "NewRun" or "TaskContext" or "RequalifyExternalRefChange"
                or "RequalificationDryRun" or "Speed" or "ModelTier") continue;
            resume.Add(key);
            if (!flag) resume.Add((string)value);
        }
        if (parameters["RepoPath"] is not string path || string.IsNullOrWhiteSpace(path))
            throw new ArgumentException("Select the target explicitly with --repo PATH or --repo .");
        if (parameters.ContainsKey("RequalifyExternalRefChange") || parameters.ContainsKey("RequalificationDryRun"))
        {
            if (string.IsNullOrWhiteSpace((string?)parameters["RequalifyExternalRefChange"])
                || !File.Exists((string?)parameters["ConfigPath"]) || parameters.ContainsKey("NewRun"))
                throw new ArgumentException("Recovery requires --requalify-external-ref-change FILE, an existing --config and no --new.");
        }
        bool json = parameters.ContainsKey("Json");
        using var session = new RunSession { ExpectedId = id, Release = pause, Monitor = !json };
        var repo = Profiles.Root(path);
        var config = Profiles.Resolve(repo, (string?)parameters["ConfigPath"],
            id != null || parameters.ContainsKey("RequalifyExternalRefChange"));
        parameters["RepoPath"] = repo;
        parameters["ConfigPath"] = config;
        session.Arguments = ["--repo", repo, "--config", config, .. resume];
        var result = new Engine(session, parameters).Run();
        if (json) Console.WriteLine(result.ToJsonString());
        return (int)result["ExitCode"]!;
    }
}
