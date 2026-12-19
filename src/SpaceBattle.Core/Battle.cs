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
    private readonly Queue<BattleOrder> orders = new();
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
        scope = new BattleScope(config, field, configureScope, scopeParent, restoredScope, restoring);

        RegisterOrderHandlers();
        RegisterCollisionHandlers(config);
        scope.ValidateLocalRegistrations(restoredScope);
        scope.LoadCollisionRule(config);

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

    internal void ClaimForScheduling(bool restoring = false)
    {
        if (Interlocked.CompareExchange(ref scheduled, 1, 0) != 0)
            throw new InvalidOperationException("This battle already belongs to a scheduler.");
        if (!restoring && orders.Count != 0)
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
        orders.Enqueue(order);
        RecordEvent(new BattleEvent(BattleEventKind.OrderReceived, order.PlayerId, order.ShipId));
    }

    public (MovementOrder Order, OrderResult Result)? ProcessNextOrder() =>
        ProcessNextCommand() is { } outcome
            ? (new MovementOrder(outcome.Order.PlayerId, outcome.Order.ShipId), outcome.Result)
            : null;

    public OrderOutcome? ProcessNextCommand()
    {
        if (!orders.TryDequeue(out var order))
            return null;

        if (Status != BattleStatus.InProgress)
            return Reject(order, OrderResult.BattleFinished);

        if (!ships.TryGetValue(order.ShipId, out var ship))
            return Reject(order, OrderResult.ShipNotFound);

        if (ship.PlayerId != order.PlayerId)
            return Reject(order, OrderResult.ShipNotOwnedByPlayer);

        if (!ship.IsActive)
            return Reject(order, OrderResult.ShipDisabled);

        try
        {
            scope.Resolve<ICommand>($"Orders.{order.Kind}", ship, order).Execute();
            return new OrderOutcome(order, OrderResult.Executed);
        }
        catch (OrderRejectedException error)
        {
            return Reject(order, error.Reason);
        }
    }

    public BattleStepResult AdvanceStep()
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

    private void RegisterOrderHandlers()
    {
        scope.Register("Orders.Move", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("Movement", ship.Item).Execute();
            var position = (Vector2D)active.Transactions.GetCurrentValue(ship.Item, nameof(Ship.Position));
            RecordEvent(new BattleEvent(BattleEventKind.ShipPositionChanged, ship.PlayerId, ship.Id, Position: position));
        }));

        scope.Register("Orders.RotateClockwise", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("RotateClockwise", ship.Item).Execute();
            var position = (Vector2D)active.Transactions.GetCurrentValue(ship.Item, nameof(Ship.Position));
            RecordEvent(new BattleEvent(BattleEventKind.ShipDirectionChanged, ship.PlayerId, ship.Id, Position: position));
        }));

        scope.Register("Orders.RotateCounterClockwise", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("RotateCounterClockwise", ship.Item).Execute();
            var position = (Vector2D)active.Transactions.GetCurrentValue(ship.Item, nameof(Ship.Position));
            RecordEvent(new BattleEvent(BattleEventKind.ShipDirectionChanged, ship.PlayerId, ship.Id, Position: position));
        }));

        scope.Register("Orders.Fire", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("Fire", ship.Item).Execute();
            var armed = active.Resolve<IArmedObjectAdapterFactory>("IArmedObject.AdapterFactory")
                .Create(active.Transactions.WrapIfActive(ship.Item));
            var pending = armed.PendingRocket;
            PublishOrDefer(() =>
            {
                var rocket = new Rocket(active, nextObjectId++, pending.OwnerPlayerId, pending.Position, pending.Direction, config.RocketSpeed);
                rockets.Add(rocket);
                PublishEvent(new BattleEvent(BattleEventKind.RocketFired, ship.PlayerId, ship.Id, ObjectId: rocket.Id, Position: rocket.Position));
            });
        }));

        scope.Register("Orders.Refuel", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            var order = (BattleOrder)args[1];
            if (!config.RefuelEnabled)
                throw new RefuelDisabledException();

            if (order.TankerShipId == ship.Id
                || !ships.TryGetValue(order.TankerShipId, out var tanker)
                || tanker.PlayerId != order.PlayerId
                || !tanker.IsActive
                || !tanker.IsTanker)
                throw new TankerUnavailableException();

            var fuelBefore = (int)active.Transactions.GetCurrentValue(ship.Item, nameof(Ship.Fuel));
            active.Register("FuelTransferRequest", (_, _) => new FuelTransferRequest(order.TransferAmount));
            active.Resolve<ICommand>("Refuel", ship.Item, tanker.Item).Execute();
            var transferred = (int)active.Transactions.GetCurrentValue(ship.Item, nameof(Ship.Fuel)) - fuelBefore;
            RecordEvent(new BattleEvent(BattleEventKind.FuelTransferred, ship.PlayerId, ship.Id, tanker.Id, Amount: transferred));
        }));
    }

    private void RegisterCollisionHandlers(BattleConfig battleConfig)
    {
        scope.Register("Collisions.Ship.Destroy", (_, args) =>
            new DestroyCollidingShipsCommand((IReadOnlyList<Ship>)args[0], DisableShip, RecordEvent));

        scope.Register("Collisions.Ship.Bounce", (active, args) =>
            new BounceCollidingShipsCommand(
                (IReadOnlyList<Ship>)args[0],
                ships.Values.Where(ship => ship.IsActive).ToArray(),
                field,
                active,
                rotation,
                RecordEvent));

        if (battleConfig.CollisionStrategies is not null)
        {
            foreach (var (key, factory) in battleConfig.CollisionStrategies)
                scope.Register(key, (_, args) => factory((IReadOnlyList<Ship>)args[0]), version: "1");
        }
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

    private void RecordEvent(BattleEvent battleEvent) =>
        PublishOrDefer(() => PublishEvent(battleEvent));

    private void PublishOrDefer(Action action)
    {
        if (scope.Transactions.Current is { } active)
            active.OnCommit(action);
        else
            action();
    }

    private void PublishEvent(BattleEvent battleEvent)
    {
        events.Add(battleEvent);
        EventRecorded?.Invoke(battleEvent);
    }

    private static void ValidateConfig(BattleConfig config, Battlefield field)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.ShipSpeed, nameof(config.ShipSpeed));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.RocketSpeed, nameof(config.RocketSpeed));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.MeteoriteSpeed, nameof(config.MeteoriteSpeed));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(config.RotationStepRadians, nameof(config.RotationStepRadians));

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
