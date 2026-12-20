using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

public sealed class BattleAgentSnapshots : IBattleSnapshotSink
{
    public const int DefaultMaxConnectionsPerPlayer = 32;

    private readonly object gate = new();
    private readonly Dictionary<(int BattleId, int PlayerId), AgentConnection> connections = new();
    private readonly Dictionary<int, int> connectionsByPlayer = new();
    private readonly int outgoingCapacity;
    private readonly int maxConnectionsPerPlayer;

    public BattleAgentSnapshots(int outgoingCapacity = 8, int maxConnectionsPerPlayer = DefaultMaxConnectionsPerPlayer)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(outgoingCapacity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConnectionsPerPlayer);
        this.outgoingCapacity = outgoingCapacity;
        this.maxConnectionsPerPlayer = maxConnectionsPerPlayer;
    }

    public int MaxConnectionsPerPlayer => maxConnectionsPerPlayer;

    public int GetPlayerConnectionCount(int playerId)
    {
        lock (gate)
            return connectionsByPlayer.GetValueOrDefault(playerId);
    }

    public void Enqueue(BattleSnapshotRequest request)
    {
        lock (gate)
        {
            Publish(request, request.Player1Id);
            Publish(request, request.Player2Id);
        }
    }

    public void NotifyMoved(int battleId, int player1Id, int player2Id, Uri reconnect)
    {
        lock (gate)
        {
            var message = new MovedMessage(battleId, reconnect);
            connections.GetValueOrDefault((battleId, player1Id))?.EnqueueMove(message);
            connections.GetValueOrDefault((battleId, player2Id))?.EnqueueMove(message);
        }
    }

    private void Publish(BattleSnapshotRequest request, int playerId)
    {
        if (connections.TryGetValue((request.BattleId, playerId), out var connection))
            connection.EnqueueSnapshot(request);
    }

    internal AgentConnection? TryAttach(int battleId, int playerId)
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
                    var count = connectionsByPlayer.GetValueOrDefault(playerId);
                    if (count >= maxConnectionsPerPlayer)
                        return null;
                    connections.Add(key, connection);
                    connectionsByPlayer[playerId] = count + 1;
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
            {
                connections.Remove(key);
                var remaining = connectionsByPlayer[playerId] - 1;
                if (remaining == 0)
                    connectionsByPlayer.Remove(playerId);
                else
                    connectionsByPlayer[playerId] = remaining;
            }
        }
    }
}

internal sealed record SnapshotMessage(int BattleId, int Step, BattleSnapshot Snapshot)
{
    public string Type => "battleSnapshot";
}

internal sealed record MovedMessage(int BattleId, Uri Reconnect)
{
    public string Type => "battleMoved";
}

internal sealed class AgentConnection(int capacity)
{
    private readonly Channel<object> outgoing = Channel.CreateBounded<object>(capacity);
    private readonly TaskCompletionSource ended = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly object snapshotGate = new();
    private int latestStep = -1;
    private int moved;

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

    public void EnqueueMove(MovedMessage message)
    {
        if (Interlocked.Exchange(ref moved, 1) == 0)
            Enqueue(message);
    }

    public bool Enqueue(object message)
    {
        if (outgoing.Writer.TryWrite(message))
            return true;
        End();
        return false;
    }
}
