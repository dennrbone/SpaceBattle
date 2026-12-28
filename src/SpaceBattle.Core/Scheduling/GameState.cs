using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpaceBattle.Core;

public sealed record GameState(int Version, int BattleId, int Player1Id, int Player2Id, BattleState Battle,
    BattleCycleState Cycle, BattleSnapshotRequest? OpenRequest, TimeSpan? ReplyTimeout, TimeSpan? WaitRemaining,
    int PacketCapacity, PacketState[] Accepted, PacketState[] Mailbox, PacketState[] Incoming, BattleEndReason? EndReason, int CompletedStep,
    string? Player1Login = null, string? Player2Login = null)
{
    public const int CurrentVersion = 1;

    public static JsonSerializerOptions Json { get; } = new(JsonSerializerDefaults.Web)
    {
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    public static GameState Create(int battleId, int player1Id, int player2Id, Battle battle, int capacity,
        TimeSpan? replyTimeout = null) =>
        new(CurrentVersion, battleId, player1Id, player2Id, battle.Capture(), new([], null, 0, []), null, replyTimeout,
            null, capacity, [], [], [], battle.Status == BattleStatus.InProgress ? null : BattleEndReason.Natural, battle.Step);

    public void Validate(IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? strategies = null,
        BattleScopeParent? scopeParent = null) =>
        Restore(strategies, scopeParent: scopeParent);

    public void Validate(IReadOnlyDictionary<string, CollisionStrategyRegistration>? versionedStrategies,
        BattleScopeParent? scopeParent = null) =>
        Restore(null, scopeParent: scopeParent, versionedStrategies: versionedStrategies);

    public Battle RestoreBattle(BattleScopeParent scopeParent,
        IReadOnlyDictionary<string, CollisionStrategyRegistration>? versionedStrategies = null) =>
        Restore(null, scopeParent: scopeParent, versionedStrategies: versionedStrategies);

    internal Battle Restore(IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? strategies,
        Action<BattleScope>? configureScope = null, BattleScopeParent? scopeParent = null,
        IReadOnlyDictionary<string, CollisionStrategyRegistration>? versionedStrategies = null)
    {
        Require(Version == CurrentVersion, "Unsupported snapshot version.");
        Require(BattleId > 0 && Player1Id != Player2Id && PacketCapacity > 0, "Invalid battle identity or capacity.");
        Require(Battle is not null && Cycle is not null && Accepted is not null && Mailbox is not null && Incoming is not null,
            "Incomplete game snapshot.");
        Require(ReplyTimeout is not { } timeout || timeout > TimeSpan.Zero &&
            timeout <= TimeSpan.FromMilliseconds(uint.MaxValue - 1), "Invalid reply timeout.");
        Require(WaitRemaining is not { } remaining || ReplyTimeout is { } limit &&
            remaining >= TimeSpan.Zero && remaining <= limit &&
            Cycle!.OpenStep is not null && Cycle.RemainingTicks == 0 && Cycle.RepliedPlayers is { Length: < 2 } && EndReason is null,
            "Invalid remaining reply time.");
        Require(EndReason != BattleEndReason.Natural || Battle!.Status != BattleStatus.InProgress, "Invalid final status.");
        Require(EndReason is not null || Battle!.Status == BattleStatus.InProgress, "Missing end reason.");
        Require(EndReason is null || Enum.IsDefined(EndReason.Value), "Unknown end reason.");
        Require(CompletedStep >= 0 && CompletedStep <= Battle!.Step &&
            (EndReason == BattleEndReason.Faulted || CompletedStep == Battle.Step), "Invalid completed step.");

        var restored = global::SpaceBattle.Core.Battle.Restore(Battle!, strategies, configureScope, scopeParent, versionedStrategies);
        Require(Cycle!.PublishedSteps is not null && Cycle.RepliedPlayers is not null &&
            Cycle.PublishedSteps.SequenceEqual(Cycle.PublishedSteps.Distinct().Order()) &&
            Cycle.PublishedSteps.All(value => value >= 0 && value <= restored.Step) &&
            Cycle.RemainingTicks is >= 0 and <= BattleCycle.WaitingTicks &&
            Cycle.RepliedPlayers.Distinct().Count() == Cycle.RepliedPlayers.Length &&
            Cycle.RepliedPlayers.All(IsParticipant), "Invalid request history.");
        Require(Cycle.PublishedSteps.Zip(Cycle.PublishedSteps.Skip(1),
            (first, second) => second - first).All(gap => gap <= BattleCycle.WaitingTicks), "Invalid gap between requests.");
        if (Cycle.OpenStep is int published)
            Require(Cycle.PublishedSteps.Length != 0 && Cycle.PublishedSteps[^1] == published, "Open step was not published.");
        if (Cycle.OpenStep is int step && EndReason is null)
        {
            Require(OpenRequest is not null && OpenRequest.Snapshot is not null && OpenRequest.BattleId == BattleId &&
                OpenRequest.Player1Id == Player1Id && OpenRequest.Player2Id == Player2Id &&
                OpenRequest.Snapshot.Step == step &&
                OpenRequest.Snapshot.Width == Battle!.Config.Width && OpenRequest.Snapshot.Height == Battle.Config.Height &&
                OpenRequest.Snapshot.Status == BattleStatus.InProgress && OpenRequest.Snapshot.WinnerPlayerId is null &&
                OpenRequest.Snapshot.Ships is not null && OpenRequest.Snapshot.Rockets is not null &&
                OpenRequest.Snapshot.Meteorites is not null &&
                (long)restored.Step - step == BattleCycle.WaitingTicks - Cycle.RemainingTicks, "Invalid open request.");
            Require(ReplyTimeout is null || Cycle.RemainingTicks != 0 || Cycle.RepliedPlayers!.Length == 2 ||
                WaitRemaining is not null, "Missing reply deadline.");
        }
        else
            Require(OpenRequest is null, "Unexpected open request.");

        var byId = new Dictionary<(int, Guid), (int Index, PacketState Packet)>();
        var byStep = new HashSet<(int, int)>();
        foreach (var packet in Accepted!)
        {
            Require(packet is not null && IsParticipant(packet.PlayerId) && packet.MessageId != Guid.Empty &&
                packet.Orders is not null && packet.Orders.Length <= Receiver.MaxOrdersPerReply &&
                Array.BinarySearch(Cycle.PublishedSteps!, packet.ReplyToStep) >= 0 &&
                byId.TryAdd((packet.PlayerId, packet.MessageId), (byId.Count, packet)) &&
                byStep.Add((packet.PlayerId, packet.ReplyToStep)), "Invalid accepted packet.");
            foreach (var order in packet!.Orders!)
            {
                Require(order is not null && order.PlayerId == packet.PlayerId, "Invalid packet order.");
                order.ToOrder(restored);
            }
        }
        if (Cycle.OpenStep is int open)
            Require(Cycle.RepliedPlayers!.Order().SequenceEqual(Accepted!.Where(p => p.ReplyToStep == open)
                .Select(p => p.PlayerId).Order()), "Reply history disagrees with receipts.");

        Require(Incoming!.Length <= PacketCapacity, "Incoming queue exceeds its capacity.");
        var previousIndex = Accepted!.Length - Mailbox!.Length - Incoming!.Length - 1;
        foreach (var packet in Mailbox.Concat(Incoming))
        {
            Require(packet is not null && packet.Orders is not null &&
                byId.TryGetValue((packet.PlayerId, packet.MessageId), out var entry) &&
                entry.Index == previousIndex + 1 && entry.Packet.ReplyToStep == packet.ReplyToStep &&
                packet.Orders.SequenceEqual(entry.Packet.Orders), "Invalid pending packet order.");
            previousIndex = byId[(packet!.PlayerId, packet.MessageId)].Index;
        }
        return restored;
    }

    private bool IsParticipant(int playerId) => playerId == Player1Id || playerId == Player2Id;

    internal static void Require([System.Diagnostics.CodeAnalysis.DoesNotReturnIf(false)] bool condition, string message)
    {
        if (!condition)
            throw new InvalidDataException(message);
    }
}

public sealed record BattleCycleState(int[] PublishedSteps, int? OpenStep, int RemainingTicks, int[] RepliedPlayers);

public sealed record PacketState(int PlayerId, int ReplyToStep, Guid MessageId, OrderState[] Orders)
{
    internal static PacketState From(int playerId, int step, Guid id, BattleOrder[] orders) =>
        new(playerId, step, id, Array.ConvertAll(orders, OrderState.From));
}

public sealed record OrderState(string Key, int PlayerId, int ObjectId, int TankerShipId, int TransferAmount,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Parameters = null)
{
    internal static OrderState From(BattleOrder order) =>
        new($"Orders.{order.Kind}", order.PlayerId, order.ShipId, order.TankerShipId, order.TransferAmount, order.Parameters);

    internal BattleOrder ToOrder(Battle battle)
    {
        GameState.Require(Key is not null && Key.StartsWith("Orders.", StringComparison.Ordinal), $"Invalid order key '{Key}'.");
        var order = ToValidatedOrder();
        GameState.Require(battle.Accepts(order), $"Unknown or invalid order '{Key}'.");
        return order;
    }

    // Called on the proxy only after validating all accepted packets and both FIFOs against this battle.
    internal BattleOrder ToValidatedOrder() =>
        new(PlayerId, ObjectId, Key["Orders.".Length..], TankerShipId, TransferAmount, Parameters);
}

public sealed record BattleState(BattleConfig Config, string[] CollisionStrategyKeys, int Step, BattleStatus Status,
    int? WinnerPlayerId, int NextObjectId, int MeteoriteSpawnIndex, ShipState[] Ships, RocketState[] Rockets,
    MeteoriteState[] Meteorites, OrderState[] Orders, BattleEvent[] Events,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BattleScopeState? Scope = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CommandQueueState? CommandQueue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TransactionState? Transactions = null);

public sealed record ShipState(int Id, int PlayerId, Vector2D Position, double Direction, double Speed,
    double BaseDirection, int DirectionStep, int Fuel, int Rockets, bool IsTanker, bool IsActive, PendingRocket? PendingRocket)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, SerializedValue>? Properties { get; init; }
}

public sealed record RocketState(int Id, int OwnerPlayerId, Vector2D Position, double Direction, double Speed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, SerializedValue>? Properties { get; init; }
}

public sealed record MeteoriteState(int Id, Vector2D Position, double Direction, double Speed)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, SerializedValue>? Properties { get; init; }
}
