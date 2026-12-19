using System.Collections.Concurrent;

namespace SpaceBattle.Core;

internal sealed class BattleDispatchThread : IDisposable
{
    // At most one outstanding notification per battle on this queue. Packet capacity is enforced by GameProxy.
    private readonly ConcurrentQueue<GameProxy> tokens = new();
    private readonly BlockingCollection<GameProxy> ready;
    private readonly Thread thread;

    public BattleDispatchThread(string name, Action<GameProxy> dispatch)
    {
        ready = new BlockingCollection<GameProxy>(tokens);
        thread = new Thread(() =>
        {
            while (ready.TryTake(out var game, Timeout.Infinite))
                dispatch(game);
        })
        {
            Name = name,
            IsBackground = true
        };
        thread.Start();
    }

    public int QueueLength => tokens.Count;

    public void Post(GameProxy game) => ready.TryAdd(game);

    public void Dispose()
    {
        ready.CompleteAdding();
        thread.Join();
        ready.Dispose();
    }
}
