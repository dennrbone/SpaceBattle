using System.Text.Json;

namespace SpaceBattle.Core;

internal sealed partial class BattleScope
{
    private void ConfigureMovement(int? movementFuelCost, string? movementJson)
    {
        var json = movementJson ?? ReadDefaultMovement(movementFuelCost.HasValue);
        var operations = LoadMovement(json, movementFuelCost);
        Register("Movement.config", (_, _) => operations);
    }

    private static void RegisterMovementDependencies(BattleScope scope)
    {
        GeneratedRegistrations.Register(scope);
        scope.Register("Commands.CheckFuel", (active, args) =>
            new CheckFuel((IGameItem)args[0], active.Resolve<int>("Movement.FuelCost")));
        scope.Register("Commands.BurnFuel", (active, args) =>
            new BurnFuel((IGameItem)args[0], active.Resolve<int>("Movement.FuelCost")));

        scope.Register("MacroCommand", (active, args) =>
        {
            var item = (IGameItem)args[0];
            var rule = (string)args[1];
            return active.GetOrCreateCommand(item, rule, () =>
            {
                var operations = active.Resolve<string[]>($"{rule}.config");
                return new MacroCommand(item, buffered =>
                    operations.Select(key => active.Resolve<ICommand>(key, buffered)).ToArray());
            });
        });
        scope.Register("Movement", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "Movement"));
    }

    private static string ReadDefaultMovement(bool withFuel)
    {
        var name = withFuel ? "MovementWithFuel" : "Movement";
        using var stream = typeof(BattleScope).Assembly.GetManifestResourceStream($"SpaceBattle.Core.Rules.{name}.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private static string[] LoadMovement(string json, int? fuelCost)
    {
        string[] operations;
        try
        {
            operations = JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException error)
        {
            throw new FormatException($"Movement must be a JSON array of operation keys. {error.Message}", error);
        }

        foreach (var key in operations)
        {
            if (key is null || !key.StartsWith("Commands.", StringComparison.Ordinal) || !shared.factories.ContainsKey(key))
                throw new FormatException($"Movement contains unknown operation '{key ?? "null"}'.");
        }

        if (operations.Count(key => key == "Commands.Move") != 1)
            throw new FormatException("Movement must contain exactly one 'Commands.Move' operation.");

        if (fuelCost is null && operations.Any(key => key is "Commands.CheckFuel" or "Commands.BurnFuel"))
            throw new FormatException("Movement requires a fuel cost when using fuel operations.");

        return operations;
    }
}
