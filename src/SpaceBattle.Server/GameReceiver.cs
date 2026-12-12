using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed class GameReceiver : IScheduledGame
{
    private readonly int gameId;
    private readonly int[] players;
    private readonly Battle battle;
    private readonly int queueCapacity;
    private readonly GameCommandQueue queue = new();
    private readonly Dictionary<int, ChannelWriter<IServerMessage>> clients = new();
    private readonly List<AgentOrders> pending = [];
    private readonly Dictionary<(int PlayerId, Guid MessageId), AgentOrders> receipts = new();
    private GameSnapshot current;
    private TaskCompletionSource? idle;
    private bool scheduled;
    private Exception? failure;

    internal GameReceiver(int gameId, Battle battle, int firstPlayerId, int secondPlayerId, int queueCapacity = 128)
    {
        this.gameId = gameId;
        this.battle = battle;
        this.queueCapacity = queueCapacity;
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
                ? OrdersReceipt.Accepted(previous)
                : OrdersReceipt.Rejected(message, "messageIdConflict");

        if (failure is not null)
            return OrdersReceipt.Rejected(message, "gameUnavailable");

        if (battle.Status != BattleStatus.InProgress)
            return OrdersReceipt.Rejected(message, "gameFinished");

        if (message.ReplyToStep < battle.Step)
            return OrdersReceipt.Rejected(message, "staleReply", battle.Step);

        if (message.ReplyToStep > battle.Step)
            return OrdersReceipt.Rejected(message, "futureReply", battle.Step);

        if (pending.Exists(packet => packet.PlayerId == message.PlayerId))
            return OrdersReceipt.Rejected(message, "alreadySubmitted");

        // A packet that cannot fit on its own must be reduced before retrying.
        if (message.Orders.Length > queueCapacity)
            return OrdersReceipt.Rejected(message, "tooManyOrders");

        var remainingCapacity = Math.Max(0, queueCapacity - pending.Sum(packet => packet.Orders.Length));
        if (message.Orders.Length > remainingCapacity)
            return OrdersReceipt.Rejected(message, "roundQueueFull");

        pending.Add(message);
        receipts.Add((message.PlayerId, message.MessageId), message);
        if (pending.Count == players.Length)
        {
            foreach (var packet in pending)
            {
                foreach (var order in packet.Orders)
                {
                    queue.Enqueue(new GameCommand(() =>
                    {
                        battle.Submit(order);
                        battle.ProcessNextCommand();
                    }));
                }
            }

            queue.Enqueue(new GameCommand(Advance));
            scheduled = true;
            worker.Schedule(this);
        }

        return OrdersReceipt.Accepted(message);
    }

    internal Task WhenIdle()
    {
        if (!scheduled)
            return Task.CompletedTask;

        return (idle ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).Task;
    }

    public bool ExecuteQuantum(int limit, TimeSpan timeBudget)
    {
        try
        {
            if (queue.ExecuteQuantum(limit, timeBudget))
                return true;
        }
        catch (Exception error)
        {
            failure = error;
            DisconnectAll();
        }

        scheduled = false;
        var boundary = idle;
        idle = null;
        boundary?.SetResult();
        return false;
    }

    internal void DisconnectAll()
    {
        foreach (var output in clients.Values)
            output.TryComplete();

        clients.Clear();
    }

    internal GameCheckpoint CaptureCheckpoint()
    {
        if (failure is not null)
            throw new InvalidOperationException($"Game {gameId} failed before it could be saved.", failure);

        return new GameCheckpoint(gameId, players[0], players[1], battle.CaptureCheckpoint(),
            receipts.Values.Select(packet => new PacketCheckpoint(packet.PlayerId, packet.ReplyToStep, packet.MessageId,
                packet.Orders.Select(OrderCommand.From).ToArray(), pending.Contains(packet))).ToArray());
    }

    internal static GameReceiver RestoreCheckpoint(GameCheckpoint checkpoint, int queueCapacity)
    {
        var game = new GameReceiver(checkpoint.GameId, Battle.RestoreCheckpoint(checkpoint.Battle),
            checkpoint.FirstPlayerId, checkpoint.SecondPlayerId, queueCapacity);
        foreach (var saved in checkpoint.Packets)
        {
            var packet = new AgentOrders(checkpoint.GameId, saved.PlayerId, saved.ReplyToStep, saved.MessageId,
                saved.Orders.Select(order => order.ToBattleOrder(saved.PlayerId)).ToArray());
            game.receipts.Add((packet.PlayerId, packet.MessageId), packet);
            if (saved.Pending)
                game.pending.Add(packet);
        }

        return game;
    }

    private void Advance()
    {
        battle.AdvanceStep();
        pending.Clear();
        current = new GameSnapshot(gameId, battle.Step, battle.GetSnapshot());
        foreach (var output in clients.Values)
        {
            if (!output.TryWrite(current))
                output.TryComplete();
        }
    }

    private sealed class GameCommand(Action execute) : ICommand
    {
        public void Execute() => execute();
    }
}
