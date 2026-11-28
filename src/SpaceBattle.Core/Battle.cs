namespace SpaceBattle.Core;

public sealed class Battle
{
    private readonly BattleConfig config;
    private readonly Battlefield field;
    private readonly BattleScope scope;
    private readonly Dictionary<int, Ship> ships = new();
    private readonly List<Rocket> rockets = [];
    private readonly List<Meteorite> meteorites = [];
    private readonly Queue<BattleOrder> orders = new();
    private readonly List<BattleEvent> events = [];
    private int step;
    private int nextObjectId = 1;
    private int meteoriteSpawnIndex;
    private Rocket? lastSpawnedRocket;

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
    {
        ArgumentNullException.ThrowIfNull(config);
        this.config = config;
        field = new Battlefield(config.Width, config.Height);
        ValidateConfig(config, field);
        scope = new BattleScope(config, field);

        var launcher = new RocketLauncher(SpawnRocket);
        scope.Register("RocketLauncher", (_, _) => launcher);
        scope.Register("Collisions.Ship.Destroy", (_, args) =>
            new ActionCommand(() => DestroyCollidingShips((IReadOnlyList<Ship>)args[0])));
        scope.Register("Collisions.Ship.Bounce", (_, args) =>
            new ActionCommand(() => BounceCollidingShips((IReadOnlyList<Ship>)args[0])));

        var collisionRule = config.ShipCollisionBehavior == ShipCollisionBehavior.Bounce
            ? "Collisions.Ship.Bounce"
            : "Collisions.Ship.Destroy";
        scope.Register("Collisions.Ship", (active, args) => active.Resolve<ICommand>(collisionRule, args));

        foreach (var spawn in config.InitialShips)
            AddConfiguredShip(spawn);

        RecordEvent(new BattleEvent(BattleEventKind.BattleObjectsCreated));
        RecordEvent(new BattleEvent(BattleEventKind.BattleStarted));
    }

    public BattleStatus Status { get; private set; } = BattleStatus.InProgress;
    public int? WinnerPlayerId { get; private set; }
    public int Step => step;
    public IReadOnlyList<BattleEvent> Events => events;
    public event Action<BattleEvent>? EventRecorded;

    public Ship AddShip(int shipId, int playerId, Vector2D position, Vector2D velocity, int fuel)
    {
        if (!field.Contains(position.X, position.Y))
            throw new ArgumentOutOfRangeException(nameof(position));

        var ship = new Ship(shipId, playerId, position, Math.Atan2(velocity.Y, velocity.X), double.Hypot(velocity.X, velocity.Y), fuel);
        ships.Add(shipId, ship);
        return ship;
    }

    public BattleSnapshot GetSnapshot() => new(
        config.Width,
        config.Height,
        step,
        Status,
        WinnerPlayerId,
        ships.Values.Select(ship => ship.ToSnapshot()).ToArray(),
        rockets.Select(rocket => rocket.ToSnapshot()).ToArray(),
        meteorites.Select(meteorite => meteorite.ToSnapshot()).ToArray());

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

        return order.Kind switch
        {
            BattleOrderKind.Move => ExecuteMove(order, ship),
            BattleOrderKind.RotateClockwise => ExecuteRotate(order, ship, "RotateClockwise"),
            BattleOrderKind.RotateCounterClockwise => ExecuteRotate(order, ship, "RotateCounterClockwise"),
            BattleOrderKind.Fire => ExecuteFire(order, ship),
            _ => ExecuteRefuel(order, ship)
        };
    }

    public BattleStepResult AdvanceStep()
    {
        if (Status != BattleStatus.InProgress)
            return new BattleStepResult(step, Status, WinnerPlayerId);

        step++;
        MoveMeteorites();
        SpawnPeriodicMeteorite();
        MoveRockets();
        ResolveCollisions();
        DetermineOutcome();
        return new BattleStepResult(step, Status, WinnerPlayerId);
    }

    private Ship AddConfiguredShip(ShipSpawn spawn)
    {
        if (!field.Contains(spawn.Position.X, spawn.Position.Y))
            throw new ArgumentOutOfRangeException(nameof(spawn), "Ship spawn position is outside the battlefield.");

        var speed = spawn.Speed ?? config.ShipSpeed;
        ArgumentOutOfRangeException.ThrowIfNegative(speed, nameof(spawn));

        var ship = new Ship(spawn.ShipId, spawn.PlayerId, spawn.Position, spawn.Direction, speed, spawn.Fuel, spawn.Rockets, spawn.IsTanker);
        ships.Add(spawn.ShipId, ship);
        return ship;
    }

    private OrderOutcome ExecuteMove(BattleOrder order, Ship ship)
    {
        var movement = scope.Resolve<ICommand>("Movement", ship.Item);
        try
        {
            movement.Execute();
        }
        catch (InsufficientFuelException)
        {
            return Reject(order, OrderResult.InsufficientFuel);
        }
        catch (OutsideBattlefieldException)
        {
            return Reject(order, OrderResult.OutsideBattlefield);
        }

        RecordEvent(new BattleEvent(BattleEventKind.ShipPositionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
        return new OrderOutcome(order, OrderResult.Executed);
    }

    private OrderOutcome ExecuteRotate(BattleOrder order, Ship ship, string rule)
    {
        scope.Resolve<ICommand>(rule, ship.Item).Execute();
        RecordEvent(new BattleEvent(BattleEventKind.ShipDirectionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
        return new OrderOutcome(order, OrderResult.Executed);
    }

    private OrderOutcome ExecuteFire(BattleOrder order, Ship ship)
    {
        var fire = scope.Resolve<ICommand>("Fire", ship.Item);
        try
        {
            fire.Execute();
        }
        catch (InsufficientRocketsException)
        {
            return Reject(order, OrderResult.InsufficientRockets);
        }

        var rocket = lastSpawnedRocket!;
        RecordEvent(new BattleEvent(BattleEventKind.RocketFired, ship.PlayerId, ship.Id, ObjectId: rocket.Id, Position: rocket.Position));
        return new OrderOutcome(order, OrderResult.Executed);
    }

    private OrderOutcome ExecuteRefuel(BattleOrder order, Ship ship)
    {
        if (!config.RefuelEnabled)
            return Reject(order, OrderResult.RefuelDisabled);

        if (order.TankerShipId == ship.Id
            || !ships.TryGetValue(order.TankerShipId, out var tanker)
            || tanker.PlayerId != order.PlayerId
            || !tanker.IsActive
            || !tanker.IsTanker)
            return Reject(order, OrderResult.TankerUnavailable);

        var fuelBefore = ship.Fuel;
        try
        {
            scope.Resolve<ICommand>("Commands.TransferFuel", ship.Item, tanker.Item, order.TransferAmount).Execute();
        }
        catch (InvalidRefuelAmountException)
        {
            return Reject(order, OrderResult.InvalidRefuelAmount);
        }
        catch (InsufficientFuelException)
        {
            return Reject(order, OrderResult.InsufficientFuel);
        }

        var transferred = ship.Fuel - fuelBefore;
        RecordEvent(new BattleEvent(BattleEventKind.FuelTransferred, ship.PlayerId, ship.Id, tanker.Id, Amount: transferred));
        return new OrderOutcome(order, OrderResult.Executed);
    }

    private Rocket SpawnRocket(int ownerPlayerId, Vector2D position, double direction)
    {
        var rocket = new Rocket(nextObjectId++, ownerPlayerId, position, direction, config.RocketSpeed);
        rockets.Add(rocket);
        lastSpawnedRocket = rocket;
        return rocket;
    }

    private void MoveMeteorites()
    {
        for (var i = meteorites.Count - 1; i >= 0; i--)
        {
            var meteorite = meteorites[i];
            try
            {
                scope.Resolve<ICommand>("StraightMove", meteorite.Item).Execute();
                RecordEvent(new BattleEvent(BattleEventKind.MeteoriteMoved, ObjectId: meteorite.Id, Position: meteorite.Position));
            }
            catch (OutsideBattlefieldException)
            {
                meteorites.RemoveAt(i);
            }
        }
    }

    private void SpawnPeriodicMeteorite()
    {
        if (config.MeteoriteSpawnPeriod is not int period || step % period != 0)
            return;

        var spawn = config.MeteoriteSpawns[meteoriteSpawnIndex % config.MeteoriteSpawns.Count];
        meteoriteSpawnIndex++;
        var meteorite = new Meteorite(nextObjectId++, spawn.Position, spawn.Direction, config.MeteoriteSpeed);
        meteorites.Add(meteorite);
        RecordEvent(new BattleEvent(BattleEventKind.MeteoriteSpawned, ObjectId: meteorite.Id, Position: meteorite.Position));
    }

    private void MoveRockets()
    {
        for (var i = rockets.Count - 1; i >= 0; i--)
        {
            var rocket = rockets[i];
            try
            {
                scope.Resolve<ICommand>("StraightMove", rocket.Item).Execute();
            }
            catch (OutsideBattlefieldException)
            {
                rockets.RemoveAt(i);
            }
        }
    }

    private void ResolveCollisions()
    {
        ResolveRocketCollisions();
        ResolveMeteoriteCollisions();
        ResolveShipCollisions();
    }

    private void ResolveRocketCollisions()
    {
        for (var i = rockets.Count - 1; i >= 0; i--)
        {
            var rocket = rockets[i];
            var hitShips = ships.Values.Where(ship => ship.IsActive && ship.Position == rocket.Position).ToArray();
            if (hitShips.Length == 0)
                continue;

            rockets.RemoveAt(i);
            RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, ObjectId: rocket.Id, Position: rocket.Position));
            foreach (var ship in hitShips)
                DisableShip(ship);
        }
    }

    private void ResolveMeteoriteCollisions()
    {
        foreach (var meteorite in meteorites)
        {
            var hitShips = ships.Values.Where(ship => ship.IsActive && ship.Position == meteorite.Position).ToArray();
            if (hitShips.Length == 0)
                continue;

            RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, ObjectId: meteorite.Id, Position: meteorite.Position));
            foreach (var ship in hitShips)
                DisableShip(ship);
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

    private void DestroyCollidingShips(IReadOnlyList<Ship> collidingShips)
    {
        RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, Position: collidingShips[0].Position));
        foreach (var ship in collidingShips)
            DisableShip(ship);
    }

    private void BounceCollidingShips(IReadOnlyList<Ship> collidingShips)
    {
        RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, Position: collidingShips[0].Position));
        foreach (var ship in collidingShips)
        {
            ship.Item.SetValue(nameof(Ship.Direction), ship.Direction + Math.PI);
            RecordEvent(new BattleEvent(BattleEventKind.ShipDirectionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
            try
            {
                scope.Resolve<ICommand>("StraightMove", ship.Item).Execute();
                RecordEvent(new BattleEvent(BattleEventKind.ShipPositionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
            }
            catch (OutsideBattlefieldException)
            {
            }
        }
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

    private void RecordEvent(BattleEvent battleEvent)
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
    InvalidRefuelAmount
}
