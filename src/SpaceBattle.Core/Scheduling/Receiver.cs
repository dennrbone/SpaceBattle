using System.Collections.Concurrent;

namespace SpaceBattle.Core;

public enum ReplyReceipt
{
    Accepted,
    RetryLater,
    UnknownBattle,
    NotParticipant,
    WrongOrderPlayer,
    BattleClosed,
    ClosedGeneration,
    UnknownGeneration,
    NotPublished,
    AlreadyReplied,
    TooManyOrders,
    MessageIdConflict
}

/// <summary>On a fault, Step is the last completed boundary and Snapshot is unavailable.</summary>
public sealed record BattleFinished(int BattleId, int Step, BattleSnapshot? Snapshot, BattleEndReason Reason);

public sealed class Receiver
{
    public const int MaxOrdersPerReply = 32;

    private readonly ConcurrentDictionary<int, GameProxy> games;
    private readonly ConcurrentDictionary<int, BattleReceipts> closed;

    internal Receiver(ConcurrentDictionary<int, GameProxy> games, ConcurrentDictionary<int, BattleReceipts> closed)
    {
        this.games = games;
        this.closed = closed;
    }

    /// <summary>Use the player ID from the authenticated session, never from the wire payload.</summary>
    public ReplyReceipt Receive(
        int battleId, int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders) =>
        Receive(battleId, playerId, replyToStep, messageId, orders, out _);

    /// <summary>Reports the open generation at the time a step mismatch is rejected.</summary>
    public ReplyReceipt Receive(int battleId, int playerId, int replyToStep, Guid messageId,
        IReadOnlyList<BattleOrder> orders, out int? expectedReplyToStep)
    {
        ArgumentNullException.ThrowIfNull(orders);
        expectedReplyToStep = null;
        if (games.TryGetValue(battleId, out var game))
            return game.Receive(playerId, replyToStep, messageId, orders, out expectedReplyToStep);
        if (closed.TryGetValue(battleId, out var receipts))
            return receipts.Check(playerId, replyToStep, messageId, orders) ?? ReplyReceipt.BattleClosed;
        return ReplyReceipt.UnknownBattle;
    }

    /// <summary>Participants can also reconnect to a closed battle to recover an accepted receipt.</summary>
    public bool IsParticipant(int battleId, int playerId) => GetBattleFinished(battleId, playerId) is not null;

    public Task<BattleFinished>? GetBattleFinished(int battleId, int playerId) =>
        games.TryGetValue(battleId, out var game) ? game.ObserveFinish(playerId) :
        closed.TryGetValue(battleId, out var receipts) ? receipts.ObserveFinish(playerId) : null;

    public BattleSnapshotRequest? GetOpenRequest(int battleId, int playerId) =>
        games.TryGetValue(battleId, out var game) && game.IsParticipant(playerId) ? game.ReadOpenRequest() : null;
}

// The accepted map is mutable only under the live proxy's gate. The terminal task is shared by both routes.
internal sealed class BattleReceipts(int player1Id, int player2Id)
{
    private readonly Dictionary<(int PlayerId, Guid MessageId), AcceptedReply> accepted = new();
    private readonly TaskCompletionSource<BattleFinished> finished = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public int Player1Id { get; } = player1Id;
    public int Player2Id { get; } = player2Id;

    public bool IsParticipant(int playerId) => playerId == Player1Id || playerId == Player2Id;

    public Task<BattleFinished>? ObserveFinish(int playerId) => IsParticipant(playerId) ? finished.Task : null;

    public void Finish(BattleFinished result) => finished.SetResult(result);

    public ReplyReceipt? Check(int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        if (!IsParticipant(playerId))
            return ReplyReceipt.NotParticipant;
        if (!accepted.TryGetValue((playerId, messageId), out var reply))
            return null;

        return reply.Step == replyToStep && reply.Orders.SequenceEqual(orders)
            ? ReplyReceipt.Accepted
            : ReplyReceipt.MessageIdConflict;
    }

    public void Accept(int playerId, int replyToStep, Guid messageId, BattleOrder[] orders) =>
        accepted.Add((playerId, messageId), new AcceptedReply(replyToStep, orders));

    private readonly record struct AcceptedReply(int Step, BattleOrder[] Orders);
}
