using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

public sealed record AgentPacket(
    int BattleId, int PlayerId, int ReplyToStep, Guid MessageId, IReadOnlyList<BattleOrder> Orders);

public enum ReceiptStatus
{
    RetryLater,
    Accepted,
    Rejected
}

public interface Receiver
{
    /// <summary>
    /// ReplyToStep identifies the published snapshot, even if the simulation has advanced.
    /// Return Accepted only after enqueueing, or RetryLater if the queue is temporarily unavailable.
    /// </summary>
    ValueTask<ReceiptStatus> ReceiveAsync(AgentPacket packet, CancellationToken cancellation);
}
