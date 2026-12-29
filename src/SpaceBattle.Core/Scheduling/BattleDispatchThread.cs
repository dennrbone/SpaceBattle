using System.Collections.Concurrent;

namespace SpaceBattle.Core;

internal sealed class BattleDispatchThread : IDisposable
{
    // At most one outstanding notification per battle on this queue. Packet capacity is enforced by GameProxy.
    private readonly ConcurrentQueue<ICommand> tokens = new();
    private readonly BlockingCollection<ICommand> ready;
    private readonly Thread thread;

    public BattleDispatchThread(string name)
    {
        ready = new BlockingCollection<ICommand>(tokens);
        thread = new Thread(() =>
        {
            while (ready.TryTake(out var command, Timeout.Infinite))
                command.Execute();
        })
        {
            Name = name,
            IsBackground = true
        };
        thread.Start();
    }

    public int QueueLength => tokens.Count;
    internal volatile bool Draining;

    public void Post(ICommand command) => ready.TryAdd(command);

    public void Dispose()
    {
        ready.CompleteAdding();
        thread.Join();
        ready.Dispose();
    }
}
