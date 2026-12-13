using System.Collections.Concurrent;

namespace SpaceBattle.Core;

internal sealed class BattleDispatchThread : IDisposable
{
    // At most one outstanding notification per battle on this queue. Packet capacity is enforced by GameProxy.
    private readonly BlockingCollection<GameProxy> ready = new();
    private readonly Thread thread;

    public BattleDispatchThread(string name, Action<GameProxy> dispatch)
    {
        thread = new Thread(() =>
        {
            foreach (var game in ready.GetConsumingEnumerable())
                dispatch(game);
        })
        {
            Name = name,
            IsBackground = true
        };
        thread.Start();
    }

    public void Post(GameProxy game) => ready.TryAdd(game);

    public void Dispose()
    {
        ready.CompleteAdding();
        thread.Join();
        ready.Dispose();
    }
}
