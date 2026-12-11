using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed class GameReceiver
{
    private readonly int gameId;
    private readonly int[] players;
    private readonly Battle battle;
    private readonly GameCommandQueue queue = new();
    private readonly Dictionary<int, ChannelWriter<IServerMessage>> clients = new();
    private readonly HashSet<int> submitted = [];
    private readonly Dictionary<(int PlayerId, Guid MessageId), AcceptedPacket> receipts = new();
    private GameSnapshot current;
    private Exception? failure;

    internal GameReceiver(int gameId, Battle battle, int firstPlayerId, int secondPlayerId)
    {
        this.gameId = gameId;
        this.battle = battle;
        players = [firstPlayerId, secondPlayerId];
        current = new GameSnapshot(gameId, battle.Step, battle.GetSnapshot());
    }

    internal bool Includes(int playerId) => Array.IndexOf(players, playerId) >= 0;

    internal bool Connect(int playerId, ChannelWriter<IServerMessage> output)
    {
        if (failure is not null)
            return false;

        if (clients.TryGetValue(playerId, out var previous))
            previous.TryComplete();

        clients[playerId] = output;
        return output.TryWrite(current);
    }

    internal OrdersReceipt Receive(AgentOrders message, ServerThread worker)
    {
        if (receipts.TryGetValue((message.PlayerId, message.MessageId), out var previous))
            return previous.ReplyToStep == message.ReplyToStep && previous.Orders.AsSpan().SequenceEqual(message.Orders)
                ? previous.Receipt
                : OrdersReceipt.Rejected(message, "messageIdConflict");

        if (failure is not null)
            return OrdersReceipt.Rejected(message, "gameUnavailable");

        if (battle.Status != BattleStatus.InProgress)
            return OrdersReceipt.Rejected(message, "gameFinished");

        if (message.ReplyToStep < battle.Step)
            return OrdersReceipt.Rejected(message, "staleReply", battle.Step);

        if (message.ReplyToStep > battle.Step)
            return OrdersReceipt.Rejected(message, "futureReply", battle.Step);

        if (!submitted.Add(message.PlayerId))
            return OrdersReceipt.Rejected(message, "alreadySubmitted");

        foreach (var order in message.Orders)
            queue.Enqueue(new GameCommand(() =>
            {
                battle.Submit(order);
                battle.ProcessNextCommand();
            }));

        var receipt = OrdersReceipt.Accepted(message);
        receipts.Add((message.PlayerId, message.MessageId), new AcceptedPacket(message.ReplyToStep, message.Orders, receipt));

        if (submitted.Count == players.Length)
        {
            queue.Enqueue(new GameCommand(Advance));
            worker.Schedule(this);
        }

        return receipt;
    }

    internal bool ExecuteQuantum(int limit)
    {
        try
        {
            return queue.ExecuteQuantum(limit);
        }
        catch (Exception error)
        {
            failure = error;
            DisconnectAll();
            return false;
        }
    }

    internal void DisconnectAll()
    {
        foreach (var output in clients.Values)
            output.TryComplete();

        clients.Clear();
    }

    private void Advance()
    {
        battle.AdvanceStep();
        submitted.Clear();
        current = new GameSnapshot(gameId, battle.Step, battle.GetSnapshot());
        foreach (var output in clients.Values)
        {
            if (!output.TryWrite(current))
                output.TryComplete();
        }
    }

    private sealed record AcceptedPacket(int ReplyToStep, BattleOrder[] Orders, OrdersReceipt Receipt);

    private sealed class GameCommand(Action execute) : ICommand
    {
        public void Execute() => execute();
    }
}
