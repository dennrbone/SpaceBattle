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
        int battleId, int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        ArgumentNullException.ThrowIfNull(orders);
        if (games.TryGetValue(battleId, out var game))
            return game.Receive(playerId, replyToStep, messageId, orders);
        if (closed.TryGetValue(battleId, out var receipts))
            return receipts.Check(playerId, replyToStep, messageId, orders) ?? ReplyReceipt.BattleClosed;
        return ReplyReceipt.UnknownBattle;
    }
}

// Mutable only under the live proxy's gate; read-only once published to Receiver's closed routes.
internal sealed class BattleReceipts(int player1Id, int player2Id)
{
    private readonly Dictionary<(int PlayerId, Guid MessageId), AcceptedReply> accepted = new();

    public int Player1Id { get; } = player1Id;
    public int Player2Id { get; } = player2Id;

    public ReplyReceipt? Check(int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        if (playerId != Player1Id && playerId != Player2Id)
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
