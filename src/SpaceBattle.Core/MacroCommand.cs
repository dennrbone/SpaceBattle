namespace SpaceBattle.Core;

public sealed class MacroCommand : ICommand
{
    private readonly GameTransactionManager? transactionManager;
    private readonly IGameItem[] sources;
    private readonly BufferedGameItem[] buffers;
    private readonly ICommand[] commands;

    public MacroCommand(
        IGameItem item,
        Func<IGameItem, ICommand[]> createCommands,
        GameTransactionManager? transactionManager = null)
        : this([item], buffered => createCommands(buffered[0]), transactionManager)
    {
    }

    public MacroCommand(
        IReadOnlyList<IGameItem> items,
        Func<IReadOnlyList<IGameItem>, ICommand[]> createCommands,
        GameTransactionManager? transactionManager = null)
    {
        ArgumentNullException.ThrowIfNull(items);
        ArgumentNullException.ThrowIfNull(createCommands);
        if (items.Count == 0)
            throw new ArgumentException("At least one game item is required.", nameof(items));

        this.transactionManager = transactionManager;
        sources = new IGameItem[items.Count];
        buffers = new BufferedGameItem[items.Count];
        for (var i = 0; i < items.Count; i++)
        {
            var source = items[i] ?? throw new ArgumentNullException(nameof(items));
            sources[i] = source;
            buffers[i] = new BufferedGameItem(source);
        }

        commands = createCommands(buffers);
    }

    internal IGameItem[] Targets => buffers.Select(buffer => buffer.Target).ToArray();
    internal ICommand[] ChildCommands => commands;

    public void Execute()
    {
        var (manager, parent) = ResolveTransactionContext();
        manager.ExecuteWithParent(parent, transaction =>
        {
            var previous = new GameTransaction?[buffers.Length];
            for (var i = 0; i < buffers.Length; i++)
                previous[i] = buffers[i].Attach(transaction);
            try
            {
                foreach (var command in commands)
                    command.Execute();
            }
            finally
            {
                for (var i = 0; i < buffers.Length; i++)
                    buffers[i].Attach(previous[i]);
            }
        });
    }

    private (GameTransactionManager Manager, GameTransaction? Parent) ResolveTransactionContext()
    {
        GameTransaction? sourceTransaction = null;
        foreach (var source in sources)
        {
            if (source is BufferedGameItem { ActiveTransaction: { } active })
            {
                if (sourceTransaction is not null && !ReferenceEquals(sourceTransaction, active))
                    throw new InvalidOperationException("Cannot enlist game items from different active transactions.");
                sourceTransaction = active;
            }
        }

        if (sourceTransaction is not null)
        {
            if (transactionManager is not null && !ReferenceEquals(transactionManager, sourceTransaction.Manager))
                throw new InvalidOperationException("Cannot enlist a game item from another transaction manager.");
            return (sourceTransaction.Manager, sourceTransaction);
        }

        var manager = transactionManager ?? BattleScope.Current?.Transactions ?? new GameTransactionManager();
        return (manager, manager.Current);
    }
}
