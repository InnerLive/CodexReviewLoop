using System.Collections;

namespace ReviewLoop;

internal sealed partial class Configuration
{
    static readonly string[] RoleNames = ["Reviewer", "Architect", "Fixer", "Critic", "LessonsLearned", "ReviewClassifier"];
    static readonly string[] Tiers = ["Auto", "Economy", "Balanced", "Quality"];

    static string ValidateTier(object value) =>
        Tiers.FirstOrDefault(t => t.Equals(value as string, StringComparison.OrdinalIgnoreCase))
        ?? throw new InvalidDataException("Model tier must be Auto, Economy, Balanced, or Quality.");

    static Dictionary<string, RoleModel> ParseRoles(object? value, bool legacy)
    {
        var roles = new Dictionary<string, RoleModel>(StringComparer.OrdinalIgnoreCase);
        if (value is null) return roles;
        if (value is not Hashtable map) throw new InvalidDataException("Role settings must be a table.");
        foreach (string role in map.Keys)
        {
            if (!RoleNames.Contains(role, StringComparer.OrdinalIgnoreCase))
            {
                if (!legacy) throw new InvalidDataException($"RoleOverrides contains unknown role '{role}'.");
                if (!role.Equals("PointFixer", StringComparison.OrdinalIgnoreCase)) continue;
            }
            if (map[role] is not Hashtable pair || pair["Thinking"] is not string effort ||
                effort.ToLowerInvariant() is not ("low" or "medium" or "high" or "xhigh" or "max"))
                throw new InvalidDataException($"Role '{role}' requires a supported Thinking value.");
            roles.Add(role, new(Line(pair["Model"], role + ".Model"), effort.ToLowerInvariant()));
        }
        return roles;
    }

    internal (string Tier, string Source) SelectTier(string? requested)
    {
        if (!string.IsNullOrEmpty(requested)) return (ValidateTier(requested), "command line");
        if (ModelTier != null) return (ModelTier, "profile");
        const string variable = "CODEX_REVIEW_LOOP_MODEL_TIER";
        var value = Environment.GetEnvironmentVariable(variable);
        if (string.IsNullOrEmpty(value) && OperatingSystem.IsWindows())
            value = Environment.GetEnvironmentVariable(variable, EnvironmentVariableTarget.User);
        return string.IsNullOrEmpty(value) ? ("Auto", "default") : (ValidateTier(value), variable);
    }

    internal void RequireCompatibleTier(string? requested, ModelSettings settings)
    {
        if (string.IsNullOrEmpty(requested)) return;
        var tier = ValidateTier(requested);
        if (tier != "Auto" && tier != settings.Tier)
            throw new InvalidDataException("A different model tier requires --new. Omit --model-tier to resume.");
    }

    internal static Dictionary<string, RoleModel> Presets(string tier)
    {
        if (tier is not ("Economy" or "Balanced" or "Quality"))
            throw new InvalidDataException($"Unresolved model tier '{tier}'.");
        var analysis = tier == "Quality" ? "gpt-6.2-astra" : "gpt-6.2-sol";
        var effort = tier == "Economy" ? "medium" : "high";
        return new(StringComparer.OrdinalIgnoreCase)
        {
            ["Reviewer"] = new(analysis, "high"),
            ["Architect"] = new(analysis, effort),
            ["Fixer"] = new("gpt-6.1-sol", effort),
            ["Critic"] = new(tier == "Economy" ? "gpt-6-luna" : "gpt-6.2-sol", "medium"),
            ["LessonsLearned"] = new("gpt-6.2-sol", "medium"),
            ["ReviewClassifier"] = new("gpt-6-luna", "low")
        };
    }

    internal ModelSettings InitializeModels((string Tier, string Source) selection, string plan,
        IReadOnlyDictionary<string, string[]> catalog)
    {
        var (tier, source) = selection;
        if (tier == "Auto")
        {
            var name = plan.ToLowerInvariant();
            tier = name is "prolite" or "pro" or "promax" ? "Balanced" : "Economy";
            source = tier == "Balanced" || name is "plus" or "team" or "business"
                ? $"ChatGPT {plan}" : "no recognized ChatGPT plan";
        }
        var settings = new ModelSettings(tier, source, Presets(tier));
        ValidateModels(settings, catalog);
        return settings;
    }

    internal void ValidateModels(ModelSettings settings, IReadOnlyDictionary<string, string[]> catalog)
    {
        if (ValidateTier(settings.Tier) == "Auto" || settings.Roles == null ||
            RoleNames.Any(role => !settings.Roles.TryGetValue(role, out var saved) ||
                saved == null || string.IsNullOrWhiteSpace(saved.Model) || string.IsNullOrWhiteSpace(saved.Thinking)))
            throw new InvalidDataException("A resolved model tier and all six role defaults are required.");
        List<string> unavailable = [];
        foreach (var role in RoleNames)
        {
            var model = Role(role, settings);
            if (!catalog.TryGetValue(model.Model, out var efforts) ||
                !efforts.Contains(model.Thinking, StringComparer.OrdinalIgnoreCase))
                unavailable.Add($"{role} ({model.Model}/{model.Thinking})");
        }
        if (unavailable.Count > 0)
            throw new InvalidDataException($"Model tier '{settings.Tier}' requires unavailable role settings: " +
                string.Join(", ", unavailable) + ". Check CLI access, --model-tier and RoleOverrides.");
    }

    internal RoleModel Role(string role, ModelSettings settings)
    {
        if (live.RoleOverrides.TryGetValue(role, out var pin)) return pin;
        var legacy = live.Roles.GetValueOrDefault(role);
        if (legacy == null && role == "Fixer") legacy = live.Roles.GetValueOrDefault("PointFixer");
        if (legacy != null)
        {
            bool shipped = role == "ReviewClassifier"
                ? legacy is { Model: "gpt-5.6-luna", Thinking: "low" }
                : legacy.Model == "gpt-5.6-sol" && (legacy.Thinking == "high" ||
                    role == "Architect" && legacy.Thinking == "max");
            if (!shipped) return legacy;
        }
        return settings.Roles.TryGetValue(role, out var preset) ? preset
            : throw new InvalidDataException($"Missing model for role '{role}' in checkpoint.");
    }
}
