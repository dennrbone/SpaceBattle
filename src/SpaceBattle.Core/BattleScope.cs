using System.Text.Json;

namespace SpaceBattle.Core;

internal sealed class BattleScope
{
    internal delegate object Factory(BattleScope scope, object[] args);

    private static readonly BattleScope shared = CreateShared();
    private readonly Dictionary<string, Factory> factories = new(StringComparer.Ordinal);
    private readonly Dictionary<IGameItem, Dictionary<string, ICommand>> ruleCommands = new(ReferenceEqualityComparer.Instance);
    private readonly BattleScope? parent;

    private BattleScope()
    {
    }

    public BattleScope(Battlefield field, int? movementFuelCost, string? movementJson = null)
        : this(new BattleConfig { MovementFuelCost = movementFuelCost, MovementJson = movementJson }, field)
    {
    }

    public BattleScope(BattleConfig config, Battlefield field)
    {
        parent = shared;
        var cost = config.MovementFuelCost.GetValueOrDefault();
        ArgumentOutOfRangeException.ThrowIfNegative(cost, "movementFuelCost");

        var json = config.MovementJson ?? ReadDefaultMovement(config.MovementFuelCost.HasValue);
        var operations = LoadMovement(json, config.MovementFuelCost);
        var fireOperations = config.RocketAmmoCost.HasValue
            ? new[] { "Commands.ConsumeRocket", "Commands.FireRocket" }
            : new[] { "Commands.FireRocket" };

        Register("Battlefield", (_, _) => field);
        Register("Movement.FuelCost", (_, _) => cost);
        Register("Movement.config", (_, _) => operations);
        Register("StraightMove.config", (_, _) => new[] { "Commands.Move" });
        Register("RotationStep", (_, _) => new RotationStep(config.RotationStepRadians));
        Register("RotateClockwise.config", (_, _) => new[] { "Commands.RotateClockwise" });
        Register("RotateCounterClockwise.config", (_, _) => new[] { "Commands.RotateCounterClockwise" });
        Register("Fire.AmmoCost", (_, _) => config.RocketAmmoCost.GetValueOrDefault());
        Register("Fire.config", (_, _) => fireOperations);
        Register("Refuel.MaxTransfer", (_, _) => config.MaxFuelTransfer);
    }

    public T Resolve<T>(string key, params object[] args) => (T)FindFactory(key)(this, args);

    internal void Register(string key, Factory factory) =>
        Resolve<ICommand>("Ioc.Register", key, factory).Execute();

    private Factory FindFactory(string key)
    {
        if (factories.TryGetValue(key, out var factory))
            return factory;

        return parent?.FindFactory(key) ?? throw new KeyNotFoundException($"IoC key '{key}' is not registered.");
    }

    private ICommand GetOrCreateCommand(IGameItem item, string rule, Func<ICommand> create)
    {
        if (!ruleCommands.TryGetValue(item, out var byRule))
        {
            byRule = new Dictionary<string, ICommand>(StringComparer.Ordinal);
            ruleCommands.Add(item, byRule);
        }

        if (!byRule.TryGetValue(rule, out var command))
        {
            command = create();
            byRule.Add(rule, command);
        }

        return command;
    }

    private static BattleScope CreateShared()
    {
        var scope = new BattleScope();
        scope.factories.Add("Ioc.Register", (active, args) =>
            new ActionCommand(() => active.factories.Add((string)args[0], (Factory)args[1])));

        GeneratedRegistrations.Register(scope);
        scope.Register("IMovingObject.Velocity", (_, args) => Ship.CalculateVelocity((IGameItem)args[0]));
        scope.Register("Commands.CheckFuel", (active, args) =>
            new CheckFuel((IGameItem)args[0], active.Resolve<int>("Movement.FuelCost")));
        scope.Register("Commands.BurnFuel", (active, args) =>
            new BurnFuel((IGameItem)args[0], active.Resolve<int>("Movement.FuelCost")));
        scope.Register("Commands.ConsumeRocket", (active, args) =>
            new ConsumeRocket((IGameItem)args[0], active.Resolve<int>("Fire.AmmoCost")));
        scope.Register("Commands.TransferFuel", (active, args) =>
            new TransferFuel((IGameItem)args[0], (IGameItem)args[1], (int)args[2], active.Resolve<int>("Refuel.MaxTransfer")));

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
        scope.Register("StraightMove", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "StraightMove"));
        scope.Register("RotateClockwise", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "RotateClockwise"));
        scope.Register("RotateCounterClockwise", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "RotateCounterClockwise"));
        scope.Register("Fire", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "Fire"));
        return scope;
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
