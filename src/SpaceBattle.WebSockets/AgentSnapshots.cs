using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

/// <summary>One open request per battle. Publication and replay share a lock, never network I/O.</summary>
public sealed class AgentSnapshots
{
    private sealed class Match(int first, int second)
    {
        public readonly int First = first;
        public readonly int Second = second;
        public BattleSnapshot Latest = null!;
        public readonly Dictionary<int, Channel<BattleSnapshot>> Listeners = [];
    }

    private readonly Dictionary<int, Match> matches = [];

    public void Publish(int battleId, int player1Id, int player2Id, BattleSnapshot snapshot)
    {
        lock (matches)
        {
            if (!matches.TryGetValue(battleId, out var match))
                matches.Add(battleId, match = new Match(player1Id, player2Id));
            if (match.First != player1Id || match.Second != player2Id)
                throw new InvalidOperationException("Battle participants cannot change.");

            match.Latest = snapshot;
            foreach (var listener in match.Listeners.Values)
                listener.Writer.TryWrite(snapshot);
        }
    }

    /// <summary>Release after the host's reconnect/receipt retention period.</summary>
    public void Remove(int battleId)
    {
        lock (matches)
        {
            if (matches.Remove(battleId, out var match))
                foreach (var listener in match.Listeners.Values)
                    listener.Writer.TryComplete();
        }
    }

    internal Channel<BattleSnapshot>? Subscribe(int battleId, int playerId)
    {
        lock (matches)
        {
            if (!matches.TryGetValue(battleId, out var match) ||
                (playerId != match.First && playerId != match.Second))
                return null;

            // A newer request supersedes a closed one, even for a slow or reconnecting agent.
            var listener = Channel.CreateBounded<BattleSnapshot>(new BoundedChannelOptions(1)
            {
                FullMode = BoundedChannelFullMode.DropOldest
            });
            if (match.Listeners.TryGetValue(playerId, out var previous))
                previous.Writer.TryComplete();
            match.Listeners[playerId] = listener;
            listener.Writer.TryWrite(match.Latest);
            return listener;
        }
    }

    internal void Unsubscribe(int battleId, int playerId, Channel<BattleSnapshot> listener)
    {
        lock (matches)
            if (matches.TryGetValue(battleId, out var match) && match.Listeners.GetValueOrDefault(playerId) == listener)
                match.Listeners.Remove(playerId);
    }
}
