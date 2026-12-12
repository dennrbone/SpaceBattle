using System.Text.Json;

namespace SpaceBattle.Core;

internal sealed partial class BattleScope
{
    internal void LoadCollisionRule(BattleConfig config)
    {
        var defaultKey = config.ShipCollisionRuleKey
            ?? (config.ShipCollisionBehavior == ShipCollisionBehavior.Bounce
                ? "Collisions.Ship.Bounce"
                : "Collisions.Ship.Destroy");
        var collisionJson = GetRuleJson(config, "Collisions.Ship")
            ?? JsonSerializer.Serialize(new[] { defaultKey });
        var operations = LoadRuleOperations("Collisions.Ship", collisionJson, "Collisions.Ship.", null, config.MovementFuelCost, config.RocketAmmoCost);
        Register("Collisions.Ship.config", (_, _) => operations);
        Register("Collisions.Ship", (active, args) => new ActionCommand(() =>
        {
            foreach (var key in active.Resolve<string[]>("Collisions.Ship.config"))
                active.Resolve<ICommand>(key, args).Execute();
        }));
    }

    private static string? GetRuleJson(BattleConfig config, string ruleName) =>
        config.RuleConfigs is not null && config.RuleConfigs.TryGetValue(ruleName, out var json) ? json : null;

    private static string ReadDefaultMovement(bool withFuel)
    {
        var name = withFuel ? "MovementWithFuel" : "Movement";
        using var stream = typeof(BattleScope).Assembly.GetManifestResourceStream($"SpaceBattle.Core.Rules.{name}.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private string[] LoadRuleOperations(
        string ruleName,
        string json,
        string requiredPrefix,
        string? requiredCommand,
        int? fuelCost,
        int? ammoCost)
    {
        string[] operations;
        try
        {
            operations = JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException error)
        {
            throw new FormatException($"{ruleName} must be a JSON array of operation keys. {error.Message}", error);
        }

        foreach (var key in operations)
        {
            if (key is null || !key.StartsWith(requiredPrefix, StringComparison.Ordinal) || !IsRegistered(key))
                throw new FormatException($"{ruleName} contains unknown operation '{key ?? "null"}'.");

            if (ruleName == "Movement" && key is not ("Commands.Move" or "Commands.CheckFuel" or "Commands.BurnFuel"))
                throw new FormatException($"{ruleName} does not allow operation '{key}'.");
        }

        if (requiredCommand is not null)
        {
            if (operations.Count(key => key == requiredCommand) != 1)
                throw new FormatException($"{ruleName} must contain exactly one '{requiredCommand}' operation.");
        }
        else if (operations.Length == 0)
        {
            throw new FormatException($"{ruleName} must contain at least one operation.");
        }

        if (fuelCost is null && operations.Any(key => key is "Commands.CheckFuel" or "Commands.BurnFuel"))
            throw new FormatException($"{ruleName} requires a fuel cost when using fuel operations.");

        if (ammoCost is null && operations.Any(key => key == "Commands.ConsumeRocket"))
            throw new FormatException($"{ruleName} requires a rocket ammo cost when using ammo operations.");

        return operations;
    }
}
