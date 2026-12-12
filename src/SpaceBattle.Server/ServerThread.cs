using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal interface IScheduledGame
{
    bool ExecuteQuantum(int commandLimit, TimeSpan timeBudget);
}

internal sealed class ServerThread : IDisposable
{
    private readonly int commandQuantum;
    private readonly TimeSpan timeBudget;
    private readonly Channel<Action> inbox;
    private readonly Queue<IScheduledGame> ready = new();
    private readonly Thread thread;

    internal ServerThread(int commandQuantum, int inboxCapacity, int quantumMilliseconds = 10)
    {
        this.commandQuantum = commandQuantum;
        timeBudget = TimeSpan.FromMilliseconds(quantumMilliseconds);
        inbox = Channel.CreateBounded<Action>(new BoundedChannelOptions(inboxCapacity) { SingleReader = true });
        thread = new Thread(Run) { IsBackground = true, Name = "SpaceBattle worker" };
        thread.Start();
    }

    internal int PendingMessages => inbox.Reader.Count;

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

    internal async Task WaitForBoundaryAsync(GameReceiver game)
    {
        var completion = new TaskCompletionSource<Task>(TaskCreationOptions.RunContinuationsAsynchronously);
        await inbox.Writer.WriteAsync(() => completion.SetResult(game.WhenIdle()));
        var boundary = await completion.Task;
        await boundary;
    }

    // Only the owning worker modifies the ready queue.
    internal void Schedule(IScheduledGame game) => ready.Enqueue(game);

    private void Run()
    {
        while (true)
        {
            if (inbox.Reader.TryRead(out var handle))
                handle();

            if (ready.TryDequeue(out var game))
            {
                if (game.ExecuteQuantum(commandQuantum, timeBudget))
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
    private readonly ConcurrentQueue<ICommand> commands = new();

    internal void Enqueue(ICommand command) => commands.Enqueue(command);

    internal bool ExecuteQuantum(int limit, TimeSpan timeBudget)
    {
        var started = Stopwatch.GetTimestamp();
        for (var executed = 0; executed < limit; executed++)
        {
            if (!commands.TryDequeue(out var command))
                return false;

            command.Execute();
            if (Stopwatch.GetElapsedTime(started) >= timeBudget)
                break;
        }

        return !commands.IsEmpty;
    }
}
