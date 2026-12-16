using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

public interface IReceiver
{
    // Accepted means queued or previously accepted. Only the receiver tracks retries and open steps.
    AgentReceipt Receive(int battleId, int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders);
}

public enum AgentReceipt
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
