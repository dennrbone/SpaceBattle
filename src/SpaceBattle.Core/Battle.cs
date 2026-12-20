namespace SpaceBattle.Core;

public sealed partial class Battle
{
    private readonly BattleConfig config;
    private readonly Battlefield field;
    private readonly BattleScope scope;
    private readonly RotationSettings rotation;
    private readonly Dictionary<int, Ship> ships = new();
    private readonly List<Rocket> rockets = [];
    private readonly List<Meteorite> meteorites = [];
    private readonly Queue<ICommand> commandQueue = new();
    private readonly List<BattleEvent> events = [];
    private int step;
    private int nextObjectId = 1;
    private int meteoriteSpawnIndex;
    private int scheduled;

    public Battle(int width, int height, int? movementFuelCost = null, string? movementJson = null)
        : this(new BattleConfig
        {
            Width = width,
            Height = height,
            MovementFuelCost = movementFuelCost,
            MovementJson = movementJson
        })
    {
    }

    public Battle(BattleConfig config)
        : this(config, null)
    {
    }

    public Battle(BattleScopeParent scopeParent, BattleConfig config) : this(config, null, scopeParent)
    {
    }

    internal Battle(BattleConfig config, Action<BattleScope>? configureScope, BattleScopeParent? scopeParent = null,
        BattleScopeState? restoredScope = null, bool restoring = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        this.config = config;
        field = new Battlefield(config.Width, config.Height);
        ValidateConfig(config, field);
        rotation = RotationSettings.FromStep(config.RotationStepRadians);
        scope = new BattleScope(config, field, configureScope, scopeParent, restoredScope, restoring, this);

        foreach (var spawn in config.InitialShips)
            AddConfiguredShip(spawn);

        RecordEvent(new BattleEvent(BattleEventKind.BattleObjectsCreated));
        RecordEvent(new BattleEvent(BattleEventKind.BattleStarted));
    }

    public BattleStatus Status { get; private set; } = BattleStatus.InProgress;
    public int? WinnerPlayerId { get; private set; }
    public int Step => step;
    public IReadOnlyList<BattleEvent> Events => events;
    public GameTransactionManager Transactions => scope.Transactions;
    public event Action<BattleEvent>? EventRecorded;

    internal BattleScope Scope => scope;
    internal BattleConfig Config => config;
    internal Ship? FindShip(int id) => ships.GetValueOrDefault(id);

    public bool Accepts(BattleOrder order) => order.Kind is not null &&
        scope.Orders.TryGetValue(order.Kind, out var definition) && definition.Accepts(order);

    internal void ClaimForScheduling(bool restoring = false)
    {
        if (Interlocked.CompareExchange(ref scheduled, 1, 0) != 0)
            throw new InvalidOperationException("This battle already belongs to a scheduler.");
        if (!restoring && commandQueue.Count != 0)
        {
            Volatile.Write(ref scheduled, 0);
            throw new InvalidOperationException("Drain the battle's orders before scheduling it.");
        }
    }

    public Ship AddShip(int shipId, int playerId, Vector2D position, Vector2D velocity, int fuel)
    {
        if (!field.Contains(position.X, position.Y))
            throw new ArgumentOutOfRangeException(nameof(position));

        var ship = new Ship(scope, shipId, playerId, position, velocity, fuel);
        ships.Add(shipId, ship);
        return ship;
    }

    public BattleSnapshot GetSnapshot()
    {
        BattleSnapshot result = null!;
        new InSeparateScopeCommand(scope, new ActionCommand(() => result = CaptureSnapshot())).Execute();
        return result;
    }

    private BattleSnapshot CaptureSnapshot() => new(
        config.Width,
        config.Height,
        step,
        Status,
        WinnerPlayerId,
        Array.AsReadOnly(ships.Values.Select(ship => ship.ToSnapshot()).ToArray()),
        Array.AsReadOnly(rockets.Select(rocket => rocket.ToSnapshot()).ToArray()),
        Array.AsReadOnly(meteorites.Select(meteorite => meteorite.ToSnapshot()).ToArray()));

    public void Submit(MovementOrder order) => Submit(BattleOrder.Move(order.PlayerId, order.ShipId));

    public void Submit(BattleOrder order)
    {
        if (!Accepts(order))
            throw new ArgumentException($"Unknown order or invalid parameters: '{order.Kind}'.", nameof(order));
        commandQueue.Enqueue(BuildOrderCommand(order));
        RecordEvent(new BattleEvent(BattleEventKind.OrderReceived, order.PlayerId, order.ShipId));
    }

    public void Submit(ICommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        _ = GetCommandDescriptor(command);
        commandQueue.Enqueue(command);
    }

    public (MovementOrder Order, OrderResult Result)? ProcessNextOrder() =>
        ProcessNextCommand() is { } outcome
            ? (new MovementOrder(outcome.Order.PlayerId, outcome.Order.ShipId), outcome.Result)
            : null;

    public bool ExecuteNextCommand()
    {
        var executed = false;
        new InSeparateScopeCommand(scope, new ActionCommand(() => executed = ExecuteNextCommandCore())).Execute();
        return executed;
    }

    private bool ExecuteNextCommandCore()
    {
        if (!commandQueue.TryDequeue(out var command))
            return false;

        if (GetCommandDescriptor(command).SourceOrder is { } order)
        {
            ExecuteOrderCommand(order, command);
            return true;
        }

        command.Execute();
        return true;
    }

    public OrderOutcome? ProcessNextCommand()
    {
        OrderOutcome? result = null;
        new InSeparateScopeCommand(scope, new ActionCommand(() => result = ProcessNextCommandCore())).Execute();
        return result;
    }

    private OrderOutcome? ProcessNextCommandCore()
    {
        if (!commandQueue.TryPeek(out var head))
            return null;

        if (GetCommandDescriptor(head).SourceOrder is not { } order)
            throw new InvalidOperationException("The next queued command is not a BattleOrder; call ExecuteNextCommand() instead.");

        commandQueue.Dequeue();
        return ExecuteOrderCommand(order, head);
    }

    private OrderOutcome ExecuteOrderCommand(BattleOrder order, ICommand command)
    {
        try
        {
            command.Execute();
            return new OrderOutcome(order, OrderResult.Executed);
        }
        catch (OrderRejectedException error)
        {
            return Reject(order, error.Reason);
        }
    }

    private ICommand BuildOrderCommand(BattleOrder order)
    {
        var childMacro = ships.TryGetValue(order.ShipId, out var ship)
            ? scope.Resolve<ICommand?>($"Orders.{scope.Orders[order.Kind].Id}.Macro", order, ship)
            : null;
        return CreateOrderCommand(order, childMacro);
    }

    internal ICommand CreateOrderCommand(BattleOrder order, ICommand? childMacro, Guid? id = null)
    {
        var definition = scope.Orders[order.Kind];
        var command = scope.Resolve<ICommand>($"Orders.{definition.Id}", order, childMacro);
        var targets = childMacro is null ? [] : GetCommandDescriptor(childMacro).Targets;

        scope.AttachCommandDescriptor(command, new CommandDescriptor(
            id ?? Guid.NewGuid(),
            $"Orders.{order.Kind}",
            targets,
            OrderParameters.Write(definition, order),
            childMacro is null ? null : [childMacro],
            order));
        return command;
    }

    internal CommandDescriptor GetCommandDescriptor(ICommand command)
    {
        if (scope.TryGetCommandDescriptor(command, out var descriptor))
            return descriptor;
        if (command is MacroCommand macro)
        {
            var generated = new CommandDescriptor(Guid.NewGuid(), "Commands.Macro", macro.Targets, Children: macro.ChildCommands);
            scope.AttachCommandDescriptor(macro, generated);
            return generated;
        }

        throw new InvalidOperationException("Only commands created through registered IoC factories or MacroCommand can be queued.");
    }

    internal bool HasGameItem(string objectId) => TryResolveGameItem(objectId, out _);

    internal IGameItem GetGameItem(string objectId)
    {
        TryResolveGameItem(objectId, out var item);
        return item!;
    }

    private bool TryResolveGameItem(string objectId, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IGameItem? item)
    {
        if (objectId.StartsWith("Ship:", StringComparison.Ordinal) &&
            int.TryParse(objectId.AsSpan(5), out var shipId) &&
            $"Ship:{shipId}" == objectId &&
            ships.TryGetValue(shipId, out var ship))
        {
            item = ship.Item;
            return true;
        }
        if (objectId.StartsWith("Rocket:", StringComparison.Ordinal) &&
            int.TryParse(objectId.AsSpan(7), out var rocketId) &&
            $"Rocket:{rocketId}" == objectId &&
            rockets.Find(r => r.Id == rocketId) is { } rocket)
        {
            item = rocket.Item;
            return true;
        }
        if (objectId.StartsWith("Meteorite:", StringComparison.Ordinal) &&
            int.TryParse(objectId.AsSpan(10), out var meteoriteId) &&
            $"Meteorite:{meteoriteId}" == objectId &&
            meteorites.Find(m => m.Id == meteoriteId) is { } meteorite)
        {
            item = meteorite.Item;
            return true;
        }

        item = null;
        return false;
    }

    public BattleStepResult AdvanceStep()
    {
        BattleStepResult result = default;
        new InSeparateScopeCommand(scope, new ActionCommand(() => result = AdvanceStepCore())).Execute();
        return result;
    }

    private BattleStepResult AdvanceStepCore()
    {
        if (Status != BattleStatus.InProgress)
            return new BattleStepResult(step, Status, WinnerPlayerId);

        step++;
        AdvanceMeteorites();
        SpawnPeriodicMeteorite();
        AdvanceRockets();
        ResolveShipCollisions();
        DetermineOutcome();
        return new BattleStepResult(step, Status, WinnerPlayerId);
    }

    internal Ship ValidateOrderShip(BattleOrder order)
    {
        if (Status != BattleStatus.InProgress)
            throw new BattleFinishedException();
        if (!ships.TryGetValue(order.ShipId, out var ship))
            throw new ShipNotFoundException();
        if (ship.PlayerId != order.PlayerId)
            throw new ShipNotOwnedByPlayerException();
        if (!ship.IsActive)
            throw new ShipDisabledException();
        return ship;
    }

    internal void ScheduleRocket(GameTransaction tx, Ship ship, PendingRocket pending)
    {
        BattleEvent fired = null!;
        tx.OnCommit(() =>
        {
            var spawned = new Rocket(scope, nextObjectId++, pending.OwnerPlayerId, pending.Position, pending.Direction, config.RocketSpeed);
            rockets.Add(spawned);
            fired = new BattleEvent(BattleEventKind.RocketFired, ship.PlayerId, ship.Id, ObjectId: spawned.Id, Position: spawned.Position);
            events.Add(fired);
        });
        tx.OnNotification(() => NotifyEventRecorded(fired));
    }

    internal static void RegisterCollisionHandlers(BattleScope scope)
    {
        scope.RegisterOperation("Collisions.Ship.Destroy", (active, args) =>
            new DestroyCollidingShipsCommand((IReadOnlyList<Ship>)args[0], active.Owner.DisableShip, active.Owner.RecordEvent),
            ["Collisions.Ship"], [], [typeof(IReadOnlyList<Ship>)]);
        scope.RegisterOperation("Collisions.Ship.Bounce", (active, args) =>
            new BounceCollidingShipsCommand(
                (IReadOnlyList<Ship>)args[0],
                active.Owner.ships.Values.Where(ship => ship.IsActive).ToArray(),
                active.Owner.field,
                active,
                active.Owner.rotation,
                active.Owner.RecordEvent), ["Collisions.Ship"], ["StraightMove"], [typeof(IReadOnlyList<Ship>)]);
    }

    private Ship AddConfiguredShip(ShipSpawn spawn)
    {
        if (!field.Contains(spawn.Position.X, spawn.Position.Y))
            throw new ArgumentOutOfRangeException(nameof(spawn), "Ship spawn position is outside the battlefield.");

        var speed = spawn.Speed ?? config.ShipSpeed;
        ArgumentOutOfRangeException.ThrowIfNegative(speed, nameof(spawn));

        var ship = new Ship(scope, spawn.ShipId, spawn.PlayerId, spawn.Position, spawn.Direction, speed, spawn.Fuel, spawn.Rockets, spawn.IsTanker);
        ships.Add(spawn.ShipId, ship);
        return ship;
    }

    private void AdvanceMeteorites()
    {
        for (var i = meteorites.Count - 1; i >= 0; i--)
        {
            var meteorite = meteorites[i];
            var start = meteorite.Position;
            var velocity = meteorite.Velocity;
            try
            {
                scope.TryMoveStraight(meteorite.Item);
                RecordEvent(new BattleEvent(BattleEventKind.MeteoriteMoved, ObjectId: meteorite.Id, Position: meteorite.Position));
            }
            catch (OutsideBattlefieldException)
            {
                meteorites.RemoveAt(i);
            }

            foreach (var cell in EnumerateStepCells(start, velocity))
                HitShipsWithMeteorite(meteorite.Id, cell);
        }
    }

    private void SpawnPeriodicMeteorite()
    {
        if (config.MeteoriteSpawnPeriod is not int period || step % period != 0)
            return;

        var spawn = config.MeteoriteSpawns[meteoriteSpawnIndex % config.MeteoriteSpawns.Count];
        meteoriteSpawnIndex++;
        var meteorite = new Meteorite(scope, nextObjectId++, spawn.Position, spawn.Direction, config.MeteoriteSpeed);
        meteorites.Add(meteorite);
        RecordEvent(new BattleEvent(BattleEventKind.MeteoriteSpawned, ObjectId: meteorite.Id, Position: meteorite.Position));
        HitShipsWithMeteorite(meteorite.Id, meteorite.Position);
    }

    private void HitShipsWithMeteorite(int meteoriteId, Vector2D cell)
    {
        var hitShips = ships.Values.Where(ship => ship.IsActive && ship.Position == cell).ToArray();
        if (hitShips.Length == 0)
            return;

        RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, ObjectId: meteoriteId, Position: cell));
        foreach (var ship in hitShips)
            DisableShip(ship);
    }

    private void AdvanceRockets()
    {
        for (var i = rockets.Count - 1; i >= 0; i--)
        {
            var rocket = rockets[i];
            var start = rocket.Position;
            var velocity = rocket.Velocity;
            var hit = false;

            foreach (var cell in EnumerateStepCells(start, velocity))
            {
                var hitShips = ships.Values
                    .Where(ship => ship.IsActive
                        && ship.Position == cell
                        && (config.AllowFriendlyFire || ship.PlayerId != rocket.OwnerPlayerId))
                    .ToArray();
                if (hitShips.Length == 0)
                    continue;

                rockets.RemoveAt(i);
                RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, ObjectId: rocket.Id, Position: cell));
                foreach (var ship in hitShips)
                    DisableShip(ship);
                hit = true;
                break;
            }

            if (hit)
                continue;

            try
            {
                scope.TryMoveStraight(rocket.Item);
            }
            catch (OutsideBattlefieldException)
            {
                rockets.RemoveAt(i);
            }
        }
    }

    private static IEnumerable<Vector2D> EnumerateStepCells(Vector2D start, Vector2D velocity)
    {
        var steps = Math.Max(Math.Abs(velocity.X), Math.Abs(velocity.Y));
        for (var s = 1; s <= steps; s++)
        {
            var x = start.X + (int)Math.Round(velocity.X * (s / (double)steps));
            var y = start.Y + (int)Math.Round(velocity.Y * (s / (double)steps));
            yield return new Vector2D(x, y);
        }
    }

    private void ResolveShipCollisions()
    {
        var collidingGroups = ships.Values
            .Where(ship => ship.IsActive)
            .GroupBy(ship => ship.Position)
            .Where(group => group.Count() > 1)
            .Select(group => group.ToArray())
            .ToArray();

        foreach (var group in collidingGroups)
            scope.Resolve<ICommand>("Collisions.Ship", (object)group).Execute();
    }

    private void DisableShip(Ship ship)
    {
        ship.IsActive = false;
        RecordEvent(new BattleEvent(BattleEventKind.ShipDisabled, ship.PlayerId, ship.Id, Position: ship.Position));
    }

    private void DetermineOutcome()
    {
        var totalPlayers = ships.Values.Select(ship => ship.PlayerId).Distinct().Count();
        if (totalPlayers < 2)
            return;

        var survivingPlayers = ships.Values
            .Where(ship => ship.IsActive)
            .Select(ship => ship.PlayerId)
            .Distinct()
            .ToArray();

        if (survivingPlayers.Length == 1)
        {
            Status = BattleStatus.Won;
            WinnerPlayerId = survivingPlayers[0];
            RecordEvent(new BattleEvent(BattleEventKind.WinnerDetermined, PlayerId: WinnerPlayerId));
        }
        else if (survivingPlayers.Length == 0)
        {
            Status = BattleStatus.Draw;
            RecordEvent(new BattleEvent(BattleEventKind.BattleDrawn));
        }
    }

    private OrderOutcome Reject(BattleOrder order, OrderResult reason)
    {
        RecordEvent(new BattleEvent(BattleEventKind.OrderRejected, order.PlayerId, order.ShipId, RejectionReason: reason));
        return new OrderOutcome(order, reason);
    }

    internal void RecordEvent(BattleEvent battleEvent)
    {
        if (scope.Transactions.Current is { } active)
        {
            active.OnCommit(() => events.Add(battleEvent));
            active.OnNotification(() => NotifyEventRecorded(battleEvent));
        }
        else
        {
            events.Add(battleEvent);
            NotifyEventRecorded(battleEvent);
        }
    }

    private void NotifyEventRecorded(BattleEvent battleEvent)
    {
        if (EventRecorded is not { } handlers)
            return;

        List<Exception>? errors = null;
        foreach (Action<BattleEvent> handler in handlers.GetInvocationList())
        {
            try
            {
                handler(battleEvent);
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }

        GameTransactionManager.ThrowNotificationErrors(errors);
    }

    private static void ValidateConfig(BattleConfig config, Battlefield field)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.ShipSpeed, nameof(config.ShipSpeed));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.RocketSpeed, nameof(config.RocketSpeed));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MeteoriteSpeed, nameof(config.MeteoriteSpeed));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.RotationStepRadians, nameof(config.RotationStepRadians));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MaxTransactionLogEntries, nameof(config.MaxTransactionLogEntries));

        if (config.RocketAmmoCost is int ammoCost)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ammoCost, nameof(config.RocketAmmoCost));

        if (config.RefuelEnabled)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MaxFuelTransfer, nameof(config.MaxFuelTransfer));

        if (config.MeteoriteSpawnPeriod is int period)
        {
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(period, nameof(config.MeteoriteSpawnPeriod));
            if (config.MeteoriteSpawns.Count == 0)
                throw new ArgumentException("Meteorite spawns are required when periodic spawning is enabled.", nameof(config));

            foreach (var spawn in config.MeteoriteSpawns)
            {
                if (!field.Contains(spawn.Position.X, spawn.Position.Y))
                    throw new ArgumentOutOfRangeException(nameof(config), "Meteorite spawn position is outside the battlefield.");
            }
        }
    }
}

public readonly record struct MovementOrder(int PlayerId, int ShipId);

public enum OrderResult
{
    Executed,
    ShipNotFound,
    ShipNotOwnedByPlayer,
    InsufficientFuel,
    OutsideBattlefield,
    ShipDisabled,
    BattleFinished,
    InsufficientRockets,
    RefuelDisabled,
    TankerUnavailable,
    InvalidRefuelAmount,
    ShipNotMoving
}
