using System.Text.Json;

namespace SpaceBattle.Core;

public enum ShipCollisionBehavior
{
    Destroy,
    Bounce
}

public sealed record ShipSpawn(
    int ShipId,
    int PlayerId,
    Vector2D Position,
    double Direction,
    int Fuel,
    int Rockets = 0,
    bool IsTanker = false,
    double? Speed = null);

public sealed record MeteoriteSpawn(
    Vector2D Position,
    double Direction);

public sealed record CollisionStrategyRegistration(
    string Version,
    Func<IReadOnlyList<Ship>, ICommand> Factory);

public sealed record BattleConfig
{
    public int Width { get; init; } = 10;
    public int Height { get; init; } = 10;
    public double ShipSpeed { get; init; } = 1d;
    public double RocketSpeed { get; init; } = 2d;
    public double MeteoriteSpeed { get; init; } = 1d;
    public double RotationStepRadians { get; init; } = Math.PI / 2;
    public int? MovementFuelCost { get; init; }
    public string? MovementJson { get; init; }
    public int? RocketAmmoCost { get; init; } = 1;
    public bool AllowFriendlyFire { get; init; }
    public bool RefuelEnabled { get; init; }
    public int MaxFuelTransfer { get; init; } = 1;
    public int? MeteoriteSpawnPeriod { get; init; }
    public IReadOnlyList<MeteoriteSpawn> MeteoriteSpawns { get; init; } = [];
    public ShipCollisionBehavior ShipCollisionBehavior { get; init; } = ShipCollisionBehavior.Destroy;
    public string? ShipCollisionRuleKey { get; init; }
    public IReadOnlyDictionary<string, string>? RuleConfigs { get; init; }

    public BattleConfig WithRulesJson(string json)
    {
        try
        {
            var rules = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json,
                new JsonSerializerOptions { AllowDuplicateProperties = false });
            if (rules is null)
                throw new FormatException("Expected a JSON object of rules.");
            return this with { RuleConfigs = rules.ToDictionary(p => p.Key, p => p.Value.GetRawText(), StringComparer.Ordinal) };
        }
        catch (JsonException error)
        {
            throw new FormatException($"Invalid rules JSON. {error.Message}", error);
        }
    }

    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? CollisionStrategies { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string, CollisionStrategyRegistration>? VersionedCollisionStrategies { get; init; }
    public int MaxTransactionLogEntries { get; init; } = GameTransactionManager.DefaultMaxChangeLogEntries;
    public IReadOnlyList<ShipSpawn> InitialShips { get; init; } = [];
}
