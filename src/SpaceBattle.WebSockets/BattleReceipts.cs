using System.Collections.Concurrent;
using System.Text.Json.Serialization;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

internal sealed record Receipt(int BattleId, int ReplyToStep, Guid MessageId, ReceiptStatus Status,
    [property: JsonIgnore] Action Delivered);

internal sealed class BattleReceipts(Receiver receiver, CancellationToken battleEnded)
{
    private sealed record Entry(AgentPacket Packet, Lazy<Task<ReceiptStatus>> Decision);
    private readonly ConcurrentDictionary<(int PlayerId, Guid MessageId), Entry> entries = new();

    public async Task<Receipt> ReceiveAsync(AgentPacket packet, CancellationToken disconnected)
    {
        var key = (packet.PlayerId, packet.MessageId);
        // GetOrAdd can run several factories. Only the winning entry starts admission.
        var entry = entries.GetOrAdd(key, _ => new Entry(packet, new Lazy<Task<ReceiptStatus>>(
            () => DecideAsync(packet))));

        if (packet.ReplyToStep != entry.Packet.ReplyToStep || !packet.Orders.SequenceEqual(entry.Packet.Orders))
            return new Receipt(packet.BattleId, packet.ReplyToStep, packet.MessageId, ReceiptStatus.Rejected, () => { });

        // A disconnect cancels only this wait. The next socket can await the same decision.
        var status = await entry.Decision.Value.WaitAsync(disconnected);
        return new Receipt(packet.BattleId, packet.ReplyToStep, packet.MessageId, status, () =>
        {
            if (status == ReceiptStatus.RetryLater)
                entries.TryRemove(new KeyValuePair<(int, Guid), Entry>(key, entry));
        });
    }

    private async Task<ReceiptStatus> DecideAsync(AgentPacket packet)
    {
        try
        {
            return await receiver.ReceiveAsync(packet, battleEnded);
        }
        catch
        {
            entries.TryRemove((packet.PlayerId, packet.MessageId), out _);
            throw;
        }
    }
}

internal sealed class ReceiptStore(Receiver receiver)
{
    private readonly ConcurrentDictionary<int, BattleReceipts> battles = new();

    public BattleReceipts For(BattleSubscription subscription)
    {
        var id = subscription.BattleId;
        var candidate = new BattleReceipts(receiver, subscription.BattleEnded);
        var receipts = battles.GetOrAdd(id, candidate);
        if (ReferenceEquals(receipts, candidate))
            subscription.BattleEnded.Register(() => battles.TryRemove(id, out _));
        return receipts;
    }
}
