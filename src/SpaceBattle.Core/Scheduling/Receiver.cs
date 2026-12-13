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
    TooManyOrders
}

public sealed class Receiver
{
    public const int MaxOrdersPerReply = 32;

    private readonly ConcurrentDictionary<int, GameProxy> games;

    internal Receiver(ConcurrentDictionary<int, GameProxy> games) => this.games = games;

    /// <summary>Use the player ID from the authenticated session, never from the wire payload.</summary>
    public ReplyReceipt Receive(
        int battleId, int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        ArgumentNullException.ThrowIfNull(orders);
        return games.TryGetValue(battleId, out var game)
            ? game.Receive(playerId, replyToStep, messageId, orders)
            : ReplyReceipt.UnknownBattle;
    }
}
