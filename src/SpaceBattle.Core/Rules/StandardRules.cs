using System.Collections.Immutable;
using System.Text.Json;

namespace SpaceBattle.Core;

internal static class StandardRules
{
    // Host registrations predating typed signatures used these two conventions.
    internal static CommandSignature? LegacyOperation(BattleScope scope, string key)
    {
        if (key.StartsWith("Collisions.Ship.", StringComparison.Ordinal))
            return new([typeof(IReadOnlyList<Ship>)], ["Collisions.Ship"], []);
        if (key.StartsWith("Commands.", StringComparison.Ordinal) && scope.HasRegistration($"RuleOperations.Movement.{key}"))
        {
            var dependencies = $"CommandDependencies.{key}";
            return new([typeof(IGameItem)], ["Movement"],
                scope.HasRegistration(dependencies) ? [.. scope.Resolve<string[]>(dependencies)] : []);
        }
        return null;
    }

    internal static void Register(BattleScope scope)
    {
        Battle.RegisterCollisionHandlers(scope);
        scope.RegisterParameter<FuelTransferRequest>("transferAmount", request => request.Amount,
            value => new FuelTransferRequest(value is int amount ? amount :
                throw new InvalidDataException("Invalid transferAmount.")));
        scope.RegisterRule(Single("Movement", "Commands.Move") with
        {
            OverrideJson = config => config.MovementJson,
            DefaultJson = config => ReadMovement(config.MovementFuelCost.HasValue)
        });
        scope.RegisterRule(Single("StraightMove", "Commands.Move"));
        scope.RegisterRule(Single("RotateClockwise", "Commands.RotateClockwise"));
        scope.RegisterRule(Single("RotateCounterClockwise", "Commands.RotateCounterClockwise"));
        scope.RegisterRule(Single("Fire", "Commands.FireRocket") with
        {
            DefaultJson = config => config.RocketAmmoCost.HasValue
                ? """["Commands.ConsumeRocket","Commands.FireRocket"]"""
                : """["Commands.FireRocket"]"""
        });
        scope.RegisterRule(Single("Refuel", "Commands.TransferFuel") with
        {
            Arguments = [typeof(IGameItem), typeof(IGameItem), typeof(FuelTransferRequest)],
            Projections = ["Commands.CheckFuel"],
            OptionalInLegacySnapshot = true
        });
        scope.RegisterRule(new RuleDefinition("Collisions.Ship", CollisionJson)
        {
            Arguments = [typeof(IReadOnlyList<Ship>)],
            Build = (active, key, args) => new ActionCommand(() =>
            {
                foreach (var operation in active.Resolve<string[]>($"{key}.config"))
                    active.Resolve<ICommand>(operation, args).Execute();
            })
        });
    }

    internal static void RegisterLocal(BattleScope scope, BattleConfig config)
    {
        if (config.VersionedCollisionStrategies is not null)
        {
            foreach (var (key, registration) in config.VersionedCollisionStrategies)
            {
                ArgumentNullException.ThrowIfNull(registration);
                ArgumentException.ThrowIfNullOrWhiteSpace(registration.Version);
                Register(key, registration.Factory, registration.Version);
            }
        }
        else if (config.CollisionStrategies is not null)
        {
            foreach (var (key, factory) in config.CollisionStrategies)
                Register(key, factory, "1");
        }

        void Register(string key, Func<IReadOnlyList<Ship>, ICommand> factory, string version)
        {
            ArgumentNullException.ThrowIfNull(factory);
            if (!key.StartsWith("Collisions.Ship.", StringComparison.Ordinal) || key == "Collisions.Ship.config")
                throw new ArgumentException($"Invalid collision operation '{key}'.");
            scope.RegisterOperation(key, (_, args) => factory((IReadOnlyList<Ship>)args[0]),
                ["Collisions.Ship"], [], [typeof(IReadOnlyList<Ship>)], version);
        }
    }

    private static RuleDefinition Single(string rule, string command) => new(rule, _ => JsonSerializer.Serialize(new[] { command }))
    {
        Required = ImmutableDictionary<string, int>.Empty.Add(command, 1)
    };

    private static string CollisionJson(BattleConfig config) => JsonSerializer.Serialize(new[]
    {
        config.ShipCollisionRuleKey ?? (config.ShipCollisionBehavior == ShipCollisionBehavior.Bounce
            ? "Collisions.Ship.Bounce" : "Collisions.Ship.Destroy")
    });

    private static string ReadMovement(bool withFuel)
    {
        var name = withFuel ? "MovementWithFuel" : "Movement";
        using var stream = typeof(BattleScope).Assembly.GetManifestResourceStream($"SpaceBattle.Core.Rules.{name}.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }
}
