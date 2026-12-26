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
        rotation = RotationSettings.FromStep(config.RotationStepRadians);
        scope = new BattleScope(config, field);

        RegisterOrderHandlers();
        RegisterCollisionHandlers(config);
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
        if (config.TurnLimit is int turnLimit)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(turnLimit, nameof(config.TurnLimit));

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
