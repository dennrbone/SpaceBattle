using System.Threading.Channels;

namespace SpaceBattle.WebSockets;

public sealed class BoundedReceiver(int capacity) : Receiver
{
    private readonly Channel<AgentPacket> queue = Channel.CreateBounded<AgentPacket>(capacity);

    public ChannelReader<AgentPacket> Packets => queue.Reader;

    public ValueTask<ReceiptStatus> ReceiveAsync(AgentPacket packet, CancellationToken cancellation)
    {
        cancellation.ThrowIfCancellationRequested();
        return ValueTask.FromResult(queue.Writer.TryWrite(packet) ? ReceiptStatus.Accepted : ReceiptStatus.RetryLater);
    }
}
