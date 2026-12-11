using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed class ServerThread : IDisposable
{
    private readonly int commandQuantum;
    private readonly Channel<Action> inbox;
    private readonly Queue<GameReceiver> ready = new();
    private readonly Thread thread;

    internal ServerThread(int commandQuantum, int inboxCapacity)
    {
        this.commandQuantum = commandQuantum;
        inbox = Channel.CreateBounded<Action>(new BoundedChannelOptions(inboxCapacity) { SingleReader = true });
        thread = new Thread(Run) { IsBackground = true, Name = "SpaceBattle worker" };
        thread.Start();
    }

    internal Task<T> Invoke<T>(Func<T> handle, T unavailable)
    {
        var completion = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        if (!inbox.Writer.TryWrite(Handle))
            return Task.FromResult(unavailable);

        return completion.Task;

        void Handle()
        {
            try
            {
                completion.SetResult(handle());
            }
            catch (Exception error)
            {
                completion.SetException(error);
            }
        }
    }

    // Only the owning worker modifies the ready queue.
    internal void Schedule(GameReceiver game) => ready.Enqueue(game);

    private void Run()
    {
        while (true)
        {
            if (inbox.Reader.TryRead(out var handle))
                handle();

            if (ready.TryDequeue(out var game))
            {
                if (game.ExecuteQuantum(commandQuantum))
                    ready.Enqueue(game);
            }
            else if (!inbox.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                return;
            }
        }
    }

    public void Dispose()
    {
        inbox.Writer.TryComplete();
        thread.Join();
    }
}

internal sealed class GameCommandQueue
{
    private readonly System.Collections.Concurrent.ConcurrentQueue<ICommand> commands = new();

    internal void Enqueue(ICommand command) => commands.Enqueue(command);

    internal bool ExecuteQuantum(int limit)
    {
        for (var executed = 0; executed < limit; executed++)
        {
            if (!commands.TryDequeue(out var command))
                return false;

            command.Execute();
        }

        return !commands.IsEmpty;
    }
}
