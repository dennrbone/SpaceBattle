using System.Runtime.CompilerServices;

namespace SpaceBattle.Core;

public enum GameTransactionState
{
    Active,
    Committed,
    RolledBack
}

public sealed record GameTransactionChange(
    long TransactionId,
    string ObjectId,
    string PropertyKey,
    object NewValue);

public sealed class GameTransactionLog
{
    private readonly List<GameTransactionChange> entries = [];

    public IReadOnlyList<GameTransactionChange> Entries => entries;

    public IReadOnlyList<GameTransactionChange> GetTransactionChanges(long transactionId) =>
        entries.Where(entry => entry.TransactionId == transactionId).ToArray();

    internal void AppendRange(IEnumerable<GameTransactionChange> changes) => entries.AddRange(changes);
}

public sealed class BufferedGameItem : IGameItem
{
    private GameTransaction? activeTransaction;

    internal BufferedGameItem(IGameItem target)
    {
        Target = Unwrap(target);
    }

    public BufferedGameItem(IGameItem target, GameTransaction transaction)
        : this(target)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        activeTransaction = transaction;
    }

    public IGameItem Target { get; }

    internal GameTransaction? ActiveTransaction => activeTransaction;

    public object GetValue(string key) => RequireTransaction().GetValue(Target, key);

    public void SetValue(string key, object value) => RequireTransaction().SetValue(Target, key, value);

    internal static IGameItem Unwrap(IGameItem item)
    {
        ArgumentNullException.ThrowIfNull(item);
        return item is BufferedGameItem buffered ? buffered.Target : item;
    }

    internal GameTransaction? Attach(GameTransaction? transaction)
    {
        var previous = activeTransaction;
        activeTransaction = transaction;
        return previous;
    }

    private GameTransaction RequireTransaction() =>
        activeTransaction ?? throw new InvalidOperationException("BufferedGameItem is not enlisted in an active transaction.");
}

public sealed class GameTransaction : IDisposable
{
    private readonly GameTransaction? parent;
    private readonly Dictionary<IGameItem, Dictionary<string, object>> pending = new(ReferenceEqualityComparer.Instance);
    private readonly List<GameTransactionChange> changes = [];
    private readonly List<Action> commitActions = [];
    private int activeChildren;

    internal GameTransaction(GameTransactionManager manager, GameTransaction? parent, long id)
    {
        Manager = manager;
        this.parent = parent;
        Id = id;
    }

    public long Id { get; }
    public GameTransactionManager Manager { get; }
    public GameTransaction? Parent => parent;
    public GameTransactionState State { get; private set; } = GameTransactionState.Active;
    public IReadOnlyList<GameTransactionChange> Changes => changes;

    public BufferedGameItem Enlist(IGameItem item)
    {
        EnsureActive();
        return new BufferedGameItem(item, this);
    }

    public GameTransaction BeginNested()
    {
        EnsureActive();
        activeChildren++;
        return Manager.CreateNested(this);
    }

    public void OnCommit(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnsureActive();
        commitActions.Add(action);
    }

    public void Commit()
    {
        EnsureActive();
        if (activeChildren > 0)
            throw new InvalidOperationException("Cannot commit a transaction while nested transactions are active.");
        if (parent is not null && parent.State != GameTransactionState.Active)
            throw new InvalidOperationException("Cannot commit a nested transaction whose parent is no longer active.");

        State = GameTransactionState.Committed;
        if (parent is not null)
        {
            parent.activeChildren--;
            foreach (var (target, values) in pending)
            {
                var parentValues = parent.GetOrCreatePending(target);
                foreach (var (key, value) in values)
                    parentValues[key] = value;
            }

            parent.changes.AddRange(changes);
            parent.commitActions.AddRange(commitActions);
            pending.Clear();
            commitActions.Clear();
            return;
        }

        foreach (var (target, values) in pending)
        {
            foreach (var (key, value) in values)
                target.SetValue(key, value);
        }

        Manager.ChangeLog.AppendRange(changes);
        var callbacks = commitActions.ToArray();
        pending.Clear();
        commitActions.Clear();
        foreach (var callback in callbacks)
            callback();
    }

    public void Rollback()
    {
        EnsureActive();
        State = GameTransactionState.RolledBack;
        if (parent is not null)
            parent.activeChildren--;
        pending.Clear();
        changes.Clear();
        commitActions.Clear();
    }

    public void Dispose()
    {
        if (State == GameTransactionState.Active)
            Rollback();
    }

    internal object GetValue(IGameItem target, string key)
    {
        EnsureActive();
        return ReadValue(target, key);
    }

    internal void SetValue(IGameItem target, string key, object value)
    {
        EnsureActive();
        GetOrCreatePending(target)[key] = value;
        changes.Add(new GameTransactionChange(Id, Manager.GetObjectId(target), key, value));
    }

    private object ReadValue(IGameItem target, string key)
    {
        if (pending.TryGetValue(target, out var values) && values.TryGetValue(key, out var value))
            return value;
        return parent is not null ? parent.ReadValue(target, key) : target.GetValue(key);
    }

    private Dictionary<string, object> GetOrCreatePending(IGameItem target)
    {
        if (!pending.TryGetValue(target, out var values))
        {
            values = new Dictionary<string, object>(StringComparer.Ordinal);
            pending[target] = values;
        }

        return values;
    }

    private void EnsureActive()
    {
        if (State != GameTransactionState.Active)
            throw new InvalidOperationException("The transaction is no longer active.");
    }
}

public sealed class GameTransactionManager
{
    private readonly ConditionalWeakTable<IGameItem, string> objectIds = new();
    private long nextTransactionId;
    private long nextObjectId;

    public GameTransactionLog ChangeLog { get; } = new();
    public GameTransaction? Current { get; private set; }

    public GameTransaction BeginTransaction() => new(this, parent: null, ++nextTransactionId);

    internal GameTransaction CreateNested(GameTransaction parent) => new(this, parent, ++nextTransactionId);

    public string GetObjectId(IGameItem item)
    {
        var target = BufferedGameItem.Unwrap(item);
        if (target is GameItem { Id: string id })
            return id;
        return objectIds.GetValue(target, _ => $"Item:{++nextObjectId}");
    }

    public object GetCurrentValue(IGameItem item, string key)
    {
        var target = BufferedGameItem.Unwrap(item);
        return Current is not null ? Current.GetValue(target, key) : target.GetValue(key);
    }

    internal IGameItem WrapIfActive(IGameItem item) =>
        Current is { } active ? active.Enlist(item) : item;

    public void Execute(Action<GameTransaction> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        ExecuteWithParent(Current, action);
    }

    public void Execute(ICommand command)
    {
        ArgumentNullException.ThrowIfNull(command);
        Execute(_ => command.Execute());
    }

    internal void ExecuteWithParent(GameTransaction? parent, Action<GameTransaction> action)
    {
        var previous = Current;
        var transaction = parent is null ? BeginTransaction() : parent.BeginNested();
        Current = transaction;
        try
        {
            action(transaction);
            Current = previous;
            transaction.Commit();
        }
        catch
        {
            Current = previous;
            if (transaction.State == GameTransactionState.Active)
                transaction.Rollback();
            throw;
        }
    }
}
