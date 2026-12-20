using System.Text.Json;

namespace SpaceBattle.Core;

internal static class RuleLoader
{
    internal static void Load(BattleScope scope, BattleConfig config, bool restoring)
    {
        var settings = config.RuleConfigs;
        if (settings is not null)
            foreach (var (key, json) in settings)
            {
                if (!scope.Rules.ContainsKey(key))
                    throw new FormatException($"Unknown rule '{key}'.");
                if (json is null)
                    throw new FormatException($"{key} must be a JSON array of operation keys.");
            }

        foreach (var rule in scope.Rules.Values)
        {
            var key = rule.Key;
            if (scope.HasLocalFactory(key) || scope.HasRegistration($"{key}.config"))
                throw new ArgumentException($"Rule '{key}' conflicts with an existing configuration.");
            if (restoring && !rule.OptionalInLegacySnapshot)
                GameState.Require(settings!.ContainsKey(key), $"Missing rule '{key}'.");
            var json = restoring ? settings!.GetValueOrDefault(key) :
                rule.OverrideJson(config) ?? settings?.GetValueOrDefault(key);
            var operations = Parse(rule, json ?? rule.DefaultJson(config));
            scope.Register($"{key}.config", (_, _) => operations.ToArray());
        }
        // Dependencies may point to a rule declared later in the same module.
        foreach (var rule in scope.Rules.Values)
            Validate(scope, rule, config, scope.Resolve<string[]>($"{rule.Key}.config"));
    }

    private static string[] Parse(RuleDefinition rule, string json)
    {
        try
        {
            return JsonSerializer.Deserialize<string[]>(json) ?? (rule.AllowEmpty
                ? throw new FormatException($"{rule.Key} must be a JSON array, not null.") : []);
        }
        catch (JsonException error)
        {
            throw new FormatException($"{rule.Key} must be a JSON array of operation keys. {error.Message}", error);
        }
    }

    internal static void Validate(BattleScope scope, RuleDefinition rule, BattleConfig config, string[] operations)
    {
        foreach (var dependency in rule.Dependencies)
            RequireDependency(scope, rule.Key, dependency);
        foreach (var key in operations)
        {
            if (key is null || !scope.HasRegistration(key) || !scope.TryGetSignature(key, out var signature))
                throw new FormatException($"{rule.Key} contains unknown operation '{key ?? "null"}'.");

            if (!rule.Allowed.Contains(key) && !signature.CompatibleRules.Contains(rule.Key))
                throw new FormatException($"{rule.Key} does not allow operation '{key}'.");
            if (!rule.Arguments.SequenceEqual(signature.Arguments) && !rule.Projections.Contains(key))
                throw new FormatException($"{rule.Key} operation '{key}' requires different arguments.");
            if (!rule.Arguments.AsSpan().StartsWith(signature.Arguments.AsSpan()))
                throw new FormatException($"{rule.Key} cannot supply arguments for '{key}'.");
            foreach (var dependency in signature.Dependencies)
                RequireDependency(scope, $"{rule.Key} operation '{key}'", dependency);
        }
        foreach (var (key, count) in rule.Required)
        {
            if (operations.Count(operation => operation == key) != count)
                throw new FormatException($"{rule.Key} must contain exactly {(count == 1 ? "one" : count)} '{key}' operation(s).");
        }
        if (operations.Length == 0 && !rule.AllowEmpty)
            throw new FormatException($"{rule.Key} must contain at least one operation.");
        rule.Validate(config, Array.AsReadOnly(operations));
    }

    private static void RequireDependency(BattleScope scope, string owner, string key)
    {
        if (!scope.HasRegistration(key))
            throw new FormatException($"{owner} requires dependency '{key}'.");
    }
}
