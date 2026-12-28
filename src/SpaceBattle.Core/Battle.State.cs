using System.Text.Json;

namespace SpaceBattle.Core;

public sealed partial class Battle
{
    internal BattleState Capture()
    {
        var rules = scope.Rules.Keys.ToDictionary(rule => rule,
            rule => JsonSerializer.Serialize(scope.Resolve<string[]>($"{rule}.config")), StringComparer.Ordinal);

        var collisionKeys = (config.VersionedCollisionStrategies?.Keys ?? config.CollisionStrategies?.Keys)?
            .Order(StringComparer.Ordinal).ToArray() ?? [];
        var settings = config with
        {
            RuleConfigs = rules,
            MovementJson = rules["Movement"],
            CollisionStrategies = null,
            VersionedCollisionStrategies = null,
            InitialShips = config.InitialShips.ToArray(),
            MeteoriteSpawns = config.MeteoriteSpawns.ToArray()
        };
        var frame = CaptureFrame(0, 0);
        return new BattleState(settings, collisionKeys,
            frame.Step, frame.Status, frame.WinnerPlayerId, frame.NextObjectId, frame.MeteoriteSpawnIndex,
            frame.Ships, frame.Rockets, frame.Meteorites, frame.Orders, frame.Events, scope.CaptureRegistrations(),
            frame.CommandQueue, frame.Transactions);
    }

    internal BattleFrame CaptureFrame(int fromEvent, long afterTransactionId = 0)
    {
        var transactions = scope.Transactions.Capture(scope, afterTransactionId);
        var serializedQueue = CommandGraphSerializer.Serialize(this, commandQueue);
        var legacyOrders = commandQueue
            .Select(command => GetCommandDescriptor(command).SourceOrder)
            .OfType<BattleOrder>()
            .Select(OrderState.From)
            .ToArray();

        return new(step, Status, WinnerPlayerId, nextObjectId, meteoriteSpawnIndex,
            ships.Values.Select(ship => new ShipState(ship.Id, ship.PlayerId, ship.Position, ship.Direction,
                (double)ship.Item.GetValue("Speed"), (double)ship.Item.GetValue("BaseDirection"),
                (int)ship.Item.GetValue("DirectionStep"), ship.Fuel, ship.Rockets, ship.IsTanker, ship.IsActive,
                ((GameItem)ship.Item).TryGetValue("PendingRocket", out var pending) ? (PendingRocket?)pending : null)
                { Properties = GameItemProperties.Ship.Capture(ship.Item, scope) }).ToArray(),
            rockets.Select(rocket => new RocketState(rocket.Id, rocket.OwnerPlayerId, rocket.Position,
                rocket.Direction, (double)rocket.Item.GetValue("Speed"))
                { Properties = GameItemProperties.Rocket.Capture(rocket.Item, scope) }).ToArray(),
            meteorites.Select(meteorite => new MeteoriteState(meteorite.Id, meteorite.Position,
                meteorite.Direction, (double)meteorite.Item.GetValue("Speed"))
                { Properties = GameItemProperties.Meteorite.Capture(meteorite.Item, scope) }).ToArray(),
            legacyOrders, events.GetRange(fromEvent, events.Count - fromEvent).ToArray(),
            serializedQueue, transactions);
    }

    internal static Battle Restore(BattleState state, IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? strategies,
        Action<BattleScope>? configureScope = null, BattleScopeParent? scopeParent = null,
        IReadOnlyDictionary<string, CollisionStrategyRegistration>? versionedStrategies = null)
    {
        GameState.Require(state.Config is not null && state.Config.InitialShips is not null && state.Config.MeteoriteSpawns is not null &&
            state.Config.RuleConfigs is not null && state.CollisionStrategyKeys is not null && state.Ships is not null &&
            state.Rockets is not null && state.Meteorites is not null && state.Orders is not null && state.Events is not null,
            "Incomplete battle state.");
        GameState.Require(state.Step >= 0 && state.NextObjectId > 0 && state.MeteoriteSpawnIndex >= 0 &&
            state.MeteoriteSpawnIndex <= state.Step && Enum.IsDefined(state.Status) &&
            (state.Status == BattleStatus.Won) == state.WinnerPlayerId.HasValue, "Invalid counters or result.");
        GameState.Require(state.Config.RuleConfigs.TryGetValue("Movement", out var movement), "Missing rule 'Movement'.");
        GameState.Require(state.Config.MovementJson == movement &&
            double.IsFinite(state.Config.ShipSpeed) && double.IsFinite(state.Config.RocketSpeed) &&
            double.IsFinite(state.Config.MeteoriteSpeed) && double.IsFinite(state.Config.RotationStepRadians) &&
            state.Config.MaxTransactionLogEntries > 0 &&
            state.Config.InitialShips.All(ship => ship is not null && double.IsFinite(ship.Direction) &&
                (ship.Speed is null || double.IsFinite(ship.Speed.Value))) &&
            state.Config.MeteoriteSpawns.All(spawn => spawn is not null && double.IsFinite(spawn.Direction)),
            "Invalid battle configuration.");

        var registrations = new Dictionary<string, CollisionStrategyRegistration>(StringComparer.Ordinal);
        foreach (var key in state.CollisionStrategyKeys!)
        {
            CollisionStrategyRegistration? registration = null;
            if (!string.IsNullOrEmpty(key))
            {
                if (versionedStrategies is not null && versionedStrategies.TryGetValue(key, out var explicitRegistration))
                    registration = explicitRegistration;
                else if (strategies is not null && strategies.TryGetValue(key, out var factory))
                    registration = new CollisionStrategyRegistration("1", factory);
            }

            if (registration is null || !registrations.TryAdd(key, registration))
                throw new InvalidDataException($"Collision strategy '{key}' is unavailable.");
        }

        var restoredConfig = state.Config! with
        {
            CollisionStrategies = null,
            VersionedCollisionStrategies = registrations.Count > 0 ? registrations : null
        };
        var battle = new Battle(restoredConfig, configureScope, scopeParent, state.Scope, restoring: true)
        {
            step = state.Step,
            Status = state.Status,
            WinnerPlayerId = state.WinnerPlayerId,
            nextObjectId = state.NextObjectId,
            meteoriteSpawnIndex = state.MeteoriteSpawnIndex
        };
        battle.ships.Clear();
        foreach (var saved in state.Ships!)
        {
            GameState.Require(saved is not null && battle.field.Contains(saved.Position.X, saved.Position.Y) &&
                double.IsFinite(saved.BaseDirection) && double.IsFinite(saved.Direction) &&
                double.IsFinite(saved.Speed) && saved.Speed >= 0, "Invalid ship state.");
            var ship = new Ship(battle.scope, saved.Id, saved.PlayerId, saved.Position, saved.BaseDirection, saved.Speed,
                saved.Fuel, saved.Rockets, saved.IsTanker) { IsActive = saved.IsActive };
            ship.Item.SetValue("DirectionStep", saved.DirectionStep);
            ship.Item.SetValue("Direction", saved.Direction);
            if (saved.PendingRocket is { } pending)
                ship.Item.SetValue("PendingRocket", pending);
            GameItemProperties.Ship.Restore(ship.Item, battle.scope, saved.Properties);
            battle.ships.Add(ship.Id, ship);
        }

        var ids = new HashSet<int>();
        foreach (var saved in state.Rockets!)
        {
            GameState.Require(saved is not null, "Missing rocket state.");
            ValidateMovingObject(saved.Id, saved.Position, saved.Direction, saved.Speed);
            var rocket = new Rocket(battle.scope, saved.Id, saved.OwnerPlayerId, saved.Position, saved.Direction, saved.Speed);
            GameItemProperties.Rocket.Restore(rocket.Item, battle.scope, saved.Properties);
            battle.rockets.Add(rocket);
        }
        foreach (var saved in state.Meteorites!)
        {
            GameState.Require(saved is not null, "Missing meteorite state.");
            ValidateMovingObject(saved.Id, saved.Position, saved.Direction, saved.Speed);
            var meteorite = new Meteorite(battle.scope, saved.Id, saved.Position, saved.Direction, saved.Speed);
            GameItemProperties.Meteorite.Restore(meteorite.Item, battle.scope, saved.Properties);
            battle.meteorites.Add(meteorite);
        }

        var restoredOrders = new List<BattleOrder>(state.Orders!.Length);
        foreach (var command in state.Orders!)
        {
            GameState.Require(command is not null, "Missing queued command.");
            restoredOrders.Add(command.ToOrder(battle));
        }

        if (state.CommandQueue is { } queueState)
        {
            foreach (var command in CommandGraphSerializer.Deserialize(battle, queueState))
                battle.commandQueue.Enqueue(command);
        }
        else
        {
            foreach (var order in restoredOrders)
                battle.commandQueue.Enqueue(battle.BuildOrderCommand(order));
        }

        if (state.Transactions is { } transactions)
            battle.scope.Transactions.Restore(battle.scope, transactions);

        battle.events.Clear();
        foreach (var entry in state.Events!)
        {
            GameState.Require(entry is not null && Enum.IsDefined(entry.Kind) &&
                (entry.RejectionReason is null || Enum.IsDefined(entry.RejectionReason.Value)), "Invalid battle event.");
            battle.events.Add(entry);
        }
        return battle;

        void ValidateMovingObject(int id, Vector2D position, double direction, double speed) =>
            GameState.Require(id > 0 && id < state.NextObjectId && ids.Add(id) && battle.field.Contains(position.X, position.Y) &&
                double.IsFinite(direction) && double.IsFinite(speed) && speed >= 0, "Invalid projectile or meteorite state.");
    }

    internal int PendingOrders => commandQueue.Count;
}
