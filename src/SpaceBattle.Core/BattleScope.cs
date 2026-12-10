using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SpaceBattle.Core;

internal sealed class BattleScope
{
    internal delegate object Factory(BattleScope scope, object[] args);

    private static readonly BattleScope shared = CreateShared();
    private readonly Dictionary<string, Factory> factories = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<IGameItem, Dictionary<string, ICommand>> ruleCommands = new();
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
        var fuelCost = config.MovementFuelCost.GetValueOrDefault();
        ArgumentOutOfRangeException.ThrowIfNegative(fuelCost, "movementFuelCost");

        Register("Battlefield", (_, _) => field);
        Register("MovementFuelCost", (_, _) => new MovementFuelCost(fuelCost));
        Register("RocketAmmoCost", (_, _) => new RocketAmmoCost(config.RocketAmmoCost.GetValueOrDefault()));
        Register("FuelTransferLimit", (_, _) => new FuelTransferLimit(config.MaxFuelTransfer));
        Register("RotationSettings", (_, _) => RotationSettings.FromStep(config.RotationStepRadians));
        Register("IMovingObject.Position.Set", (_, args) => new ActionCommand(() =>
        {
            var destination = (Vector2D)args[1];
            if (!field.Contains(destination.X, destination.Y))
                throw new OutsideBattlefieldException();

            ((IGameItem)args[0]).SetValue(nameof(IMovingObject.Position), destination);
        }));

        var movementJson = config.MovementJson
            ?? GetRuleJson(config, "Movement")
            ?? ReadDefaultMovement(config.MovementFuelCost.HasValue);
        var fireJson = GetRuleJson(config, "Fire")
            ?? (config.RocketAmmoCost.HasValue
                ? """["Commands.ConsumeRocket", "Commands.FireRocket"]"""
                : """["Commands.FireRocket"]""");
        var rotateCwJson = GetRuleJson(config, "RotateClockwise") ?? """["Commands.RotateClockwise"]""";
        var rotateCcwJson = GetRuleJson(config, "RotateCounterClockwise") ?? """["Commands.RotateCounterClockwise"]""";
        var straightMoveJson = GetRuleJson(config, "StraightMove") ?? """["Commands.Move"]""";

        var movementOperations = LoadRuleOperations("Movement", movementJson, "Commands.", "Commands.Move", config.MovementFuelCost, config.RocketAmmoCost);
        var fireOperations = LoadRuleOperations("Fire", fireJson, "Commands.", "Commands.FireRocket", config.MovementFuelCost, config.RocketAmmoCost);
        var rotateCwOperations = LoadRuleOperations("RotateClockwise", rotateCwJson, "Commands.", "Commands.RotateClockwise", config.MovementFuelCost, config.RocketAmmoCost);
        var rotateCcwOperations = LoadRuleOperations("RotateCounterClockwise", rotateCcwJson, "Commands.", "Commands.RotateCounterClockwise", config.MovementFuelCost, config.RocketAmmoCost);
        var straightMoveOperations = LoadRuleOperations("StraightMove", straightMoveJson, "Commands.", "Commands.Move", config.MovementFuelCost, config.RocketAmmoCost);

        Register("Movement.config", (_, _) => movementOperations);
        Register("Fire.config", (_, _) => fireOperations);
        Register("RotateClockwise.config", (_, _) => rotateCwOperations);
        Register("RotateCounterClockwise.config", (_, _) => rotateCcwOperations);
        Register("StraightMove.config", (_, _) => straightMoveOperations);
    }

    public T Resolve<T>(string key, params object[] args) => (T)FindFactory(key)(this, args);

    internal bool TryMoveStraight(IGameItem item)
    {
        try
        {
            Resolve<ICommand>("StraightMove", item).Execute();
            return true;
        }
        catch (ShipNotMovingException)
        {
            return false;
        }
    }

    internal void Register(string key, Factory factory) =>
        Resolve<ICommand>("Ioc.Register", key, factory).Execute();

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

    private bool IsRegistered(string key) =>
        factories.ContainsKey(key) || (parent?.IsRegistered(key) ?? false);

    private Factory FindFactory(string key)
    {
        if (factories.TryGetValue(key, out var factory))
            return factory;

        return parent?.FindFactory(key) ?? throw new KeyNotFoundException($"IoC key '{key}' is not registered.");
    }

    private ICommand GetOrCreateCommand(IGameItem item, string rule, Func<ICommand> create)
    {
        var byRule = ruleCommands.GetValue(item, static _ => new Dictionary<string, ICommand>(StringComparer.Ordinal));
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
        scope.factories["Ioc.Register"] = (active, args) =>
            new ActionCommand(() => active.factories[(string)args[0]] = (Factory)args[1]);

        GeneratedRegistrations.Register(scope);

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
