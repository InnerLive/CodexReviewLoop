using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace ReviewLoop;

// Branch creation is stronger evidence than proximity. If neither source
// identifies a unique parent, preserve the normal integration base.
public sealed class ReviewBase(GitClient git, string repo)
{
    private static readonly StringComparer Names = StringComparer.InvariantCultureIgnoreCase;
    private GitResult Run(params string[] args) => git.Run(new[] { "-C", repo }.Concat(args).ToArray());

    private string[] Lines(params string[] args)
    {
        var result = Run(args);
        return result.ExitCode == 0 ? result.Lines : Array.Empty<string>();
    }

    private string Single(params string[] args) => Lines(args) is [var line] ? line : "";

    public string Fallback()
    {
        var origin = Run("symbolic-ref", "--quiet", "--short", "refs/remotes/origin/HEAD");
        if (origin.ExitCode == 0 && !string.IsNullOrWhiteSpace(origin.Stdout)) return origin.Stdout.Trim();
        foreach (var name in new[] { "origin/main", "origin/master", "main", "master", "HEAD^", "HEAD" })
            if (Run("rev-parse", "--verify", name + "^{commit}").ExitCode == 0) return name;
        return "HEAD";
    }

    private string Resolve(string name)
    {
        var refs = name.StartsWith("refs/heads/") || name.StartsWith("refs/remotes/")
            ? new[] { name } : new[] { "refs/heads/" + name, "refs/remotes/" + name };
        return refs.FirstOrDefault(r => Run("show-ref", "--verify", "--quiet", r).ExitCode == 0) ?? "";
    }

    public string Select()
    {
        var fallback = Fallback();
        var branch = Single("branch", "--show-current");
        if (string.IsNullOrWhiteSpace(branch)) return fallback;
        var integration = Resolve(fallback);
        if (integration.Length > 0)
        {
            var target = Single("symbolic-ref", "--quiet", integration);
            if (target.Length > 0) integration = target;
            var upstream = Single("for-each-ref", "--format=%(upstream)", "refs/heads/" + branch);
            var remote = Regex.Match(integration, @"^refs/remotes/[^/]+/(.+)$", RegexOptions.IgnoreCase);
            if (Names.Equals(integration, "refs/heads/" + branch) || Names.Equals(integration, upstream)
                || (remote.Success && Names.Equals(remote.Groups[1].Value, branch)))
                return fallback;
        }
        var parent = FromReflog(branch);
        return parent.Length > 0 ? parent : FromGraph(branch, fallback);
    }

    private IEnumerable<string[]> Reflog(string name) =>
        Lines("reflog", "show", "--date=unix", "--format=%H%x09%gd%x09%gs", name)
            .Select(line => line.Split('\t', 3)).Where(fields => fields.Length == 3);

    private static string Timestamp(string selector) =>
        Regex.Match(selector, @"@\{(\d+)(?: [+-]\d{4})?\}$").Groups[1].Value;

    public string FromReflog(string branch)
    {
        const string created = "^branch: Created from (.+)$";
        var entries = Reflog("refs/heads/" + branch)
            .Where(entry => Regex.IsMatch(entry[2], created, RegexOptions.IgnoreCase)).ToArray();
        if (entries.Length != 1) return "";
        var creation = entries[0];
        var source = Regex.Match(creation[2], created).Groups[1].Value;
        if (Names.Equals(source, "HEAD"))
        {
            var time = Timestamp(creation[1]);
            if (time.Length == 0) return "";
            var move = "^checkout: moving from (.+) to " + Regex.Escape(branch) + "$";
            var sources = Reflog("HEAD")
                .Where(e => e[0] == creation[0] && Timestamp(e[1]) == time && Regex.IsMatch(e[2], move, RegexOptions.IgnoreCase))
                .Select(e => Regex.Match(e[2], move).Groups[1].Value).Distinct(Names).ToArray();
            if (sources.Length != 1) return "";
            source = sources[0];
        }
        if (source.Length == 0) return "";
        var resolved = Regex.Replace(Resolve(source), "^refs/(heads|remotes)/", "", RegexOptions.IgnoreCase);
        return Names.Equals(resolved, branch) ? "" : resolved;
    }

    private sealed record Branch(string Full, string Short, string Commit, string Upstream);

    private IEnumerable<Branch> Branches(bool local)
    {
        const string format = "--format=%(refname)%09%(refname:short)%09%(objectname)";
        foreach (var line in Lines("for-each-ref", local ? format + "%09%(upstream)" : format,
                     local ? "refs/heads" : "refs/remotes"))
        {
            var fields = line.Split('\t', local ? 4 : 3);
            if (fields.Length >= 3)
                yield return new Branch(fields[0], fields[1], fields[2], fields.Length == 4 ? fields[3] : "");
        }
    }

    private string FromGraph(string branch, string fallback)
    {
        var commit = Single("rev-parse", "--verify", fallback + "^{commit}");
        if (commit.Length == 0) return fallback;
        var locals = Branches(true).ToArray();
        var current = locals.FirstOrDefault(b => Names.Equals(b.Short, branch));
        if (current == null) return fallback;

        // A tracking branch and its remote counterpart form one family.
        var tracked = locals.Select(b => b.Upstream).ToHashSet(StringComparer.Ordinal);
        var remotes = Branches(false).Where(b => !tracked.Contains(b.Full) && !Names.Equals(current.Upstream, b.Full)
            && !Regex.IsMatch(b.Full, "^refs/remotes/[^/]+/HEAD$", RegexOptions.IgnoreCase));
        var candidates = locals.Where(b => !Names.Equals(b.Short, branch)).Concat(remotes);
        int minimum = int.MaxValue;
        string selected = fallback;
        foreach (var candidate in candidates)
        {
            if (Run("merge-base", "--is-ancestor", candidate.Full, "HEAD").ExitCode != 0 ||
                Run("merge-base", "--is-ancestor", commit, candidate.Full).ExitCode != 0) continue;
            var count = Single("rev-list", "--count", candidate.Full + "..HEAD");
            if (!int.TryParse(count, out var distance) || distance < 0 || distance > minimum) continue;
            selected = distance == minimum || candidate.Commit == commit ? fallback : candidate.Short;
            minimum = distance;
        }
        return selected;
    }
}
