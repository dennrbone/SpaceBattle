using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

public sealed class BattleAgentSnapshots : IBattleSnapshotSink
{
    private readonly object gate = new();
    private readonly Dictionary<(int BattleId, int PlayerId), AgentConnection> connections = new();
    private readonly int outgoingCapacity;

    public BattleAgentSnapshots(int outgoingCapacity = 8)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outgoingCapacity);
        this.outgoingCapacity = outgoingCapacity;
    }

    public void Enqueue(BattleSnapshotRequest request)
    {
        lock (gate)
        {
            Publish(request, request.Player1Id);
            Publish(request, request.Player2Id);
        }
    }

    private void Publish(BattleSnapshotRequest request, int playerId)
    {
        if (connections.TryGetValue((request.BattleId, playerId), out var connection))
            connection.EnqueueSnapshot(request);
    }

    internal AgentConnection Attach(int battleId, int playerId)
    {
        var connection = new AgentConnection(outgoingCapacity);
        var key = (battleId, playerId);
        while (true)
        {
            AgentConnection? previous;
            lock (gate)
            {
                if (!connections.TryGetValue(key, out previous))
                {
                    connections.Add(key, connection);
                    return connection;
                }
            }

            // Wait for this socket's admission before taking the registry lock again.
            lock (previous.AdmissionGate)
            lock (gate)
            {
                if (connections.GetValueOrDefault(key) != previous)
                    continue;
                previous.End();
                connections[key] = connection;
                return connection;
            }
        }
    }

    internal void Detach(int battleId, int playerId, AgentConnection connection)
    {
        lock (gate)
        {
            var key = (battleId, playerId);
            if (connections.GetValueOrDefault(key) == connection)
                connections.Remove(key);
        }
    }
}

internal sealed record SnapshotMessage(int BattleId, int Step, BattleSnapshot Snapshot)
{
    public string Type => "battleSnapshot";
}

internal sealed class AgentConnection(int capacity)
{
    private readonly Channel<object> outgoing = Channel.CreateBounded<object>(capacity);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object snapshotGate = new();
    private int latestStep = -1;

    public ChannelReader<object> Outgoing => outgoing.Reader;
    public Task Ended => ended.Task;
    public object AdmissionGate { get; } = new();

    public void End() => ended.TrySetResult();

    public void EnqueueSnapshot(BattleSnapshotRequest request)
    {
        lock (snapshotGate)
        {
            // Live publication can win the race with reconnect replay.
            if (request.Snapshot.Step <= latestStep)
                return;
            latestStep = request.Snapshot.Step;
            Enqueue(new SnapshotMessage(request.BattleId, latestStep, request.Snapshot));
        }
    }

    public bool Enqueue(object message)
    {
        if (outgoing.Writer.TryWrite(message))
            return true;
        End();
        return false;
    }
}
