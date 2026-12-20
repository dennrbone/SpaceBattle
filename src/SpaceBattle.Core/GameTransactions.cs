using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace SpaceBattle.Core;

public enum GameTransactionState
{
    Active,
    Committed,
    RolledBack
}

public sealed class GameTransactionConflictException(string message) : InvalidOperationException(message);

public sealed record GameTransactionChange(
    long TransactionId,
    string ObjectId,
    string PropertyKey,
    object NewValue);

public sealed record TransactionChangeState(
    long TransactionId,
    string ObjectId,
    string PropertyKey,
    SerializedValue NewValue);

public sealed record TransactionState(
    long LastTransactionId,
    long CommitSequence,
    TransactionChangeState[] ChangeLog);

public sealed class GameTransactionLog
{
    private readonly List<GameTransactionChange> entries = [];

    public GameTransactionLog(int maxEntries = GameTransactionManager.DefaultMaxChangeLogEntries)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxEntries);
        MaxEntries = maxEntries;
    }

    public int MaxEntries { get; }
    public IReadOnlyList<GameTransactionChange> Entries => entries;

    public IReadOnlyList<GameTransactionChange> GetTransactionChanges(long transactionId) =>
        entries.Where(entry => entry.TransactionId == transactionId).ToArray();

    internal void AppendRange(IEnumerable<GameTransactionChange> changes)
    {
        entries.AddRange(changes);
        TrimToLimit();
    }

    internal int PruneThrough(long transactionId) =>
        entries.RemoveAll(entry => entry.TransactionId <= transactionId);

    internal void Restore(IEnumerable<GameTransactionChange> restored)
    {
        entries.Clear();
        entries.AddRange(restored);
        TrimToLimit();
    }

    private void TrimToLimit()
    {
        if (entries.Count > MaxEntries)
            entries.RemoveRange(0, entries.Count - MaxEntries);
    }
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
    private readonly long baseVersion;
    private readonly Dictionary<IGameItem, Dictionary<string, object>> pending = new(ReferenceEqualityComparer.Instance);
    private readonly Dictionary<IGameItem, Dictionary<string, long>> readVersions = new(ReferenceEqualityComparer.Instance);
    private readonly List<GameTransactionChange> changes = [];
    private readonly List<Action> commitActions = [];
    private readonly List<Action> notificationActions = [];
    private int activeChildren;

    internal GameTransaction(GameTransactionManager manager, GameTransaction? parent, long id, long baseVersion)
    {
        Manager = manager;
        this.parent = parent;
        Id = id;
        this.baseVersion = baseVersion;
        Manager.RegisterActive();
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

    public void OnNotification(Action action)
    {
        ArgumentNullException.ThrowIfNull(action);
        EnsureActive();
        notificationActions.Add(action);
    }

    public void Commit()
    {
        EnsureActive();
        if (activeChildren > 0)
            throw new InvalidOperationException("Cannot commit a transaction while nested transactions are active.");
        if (parent is not null && parent.State != GameTransactionState.Active)
            throw new InvalidOperationException("Cannot commit a nested transaction whose parent is no longer active.");

        if (parent is not null)
        {
            State = GameTransactionState.Committed;
            Manager.UnregisterActive();
            parent.activeChildren--;
            foreach (var (target, values) in pending)
            {
                var parentValues = parent.GetOrCreatePending(target);
                foreach (var (key, value) in values)
                    parentValues[key] = value;
            }
            foreach (var (target, versions) in readVersions)
            {
                var parentReads = parent.GetOrCreateReads(target);
                foreach (var (key, version) in versions)
                    parentReads.TryAdd(key, version);
            }

            parent.changes.AddRange(changes);
            parent.commitActions.AddRange(commitActions);
            parent.notificationActions.AddRange(notificationActions);
            pending.Clear();
            readVersions.Clear();
            commitActions.Clear();
            notificationActions.Clear();
            return;
        }

        ValidateNoConflicts();
        ApplyAtomically();

        if (pending.Count > 0)
            Manager.RecordCommittedVersions(pending);

        Manager.ChangeLog.AppendRange(changes);
        State = GameTransactionState.Committed;
        Manager.UnregisterActive();

        var mandatory = commitActions.ToArray();
        var notifications = notificationActions.ToArray();
        pending.Clear();
        readVersions.Clear();
        commitActions.Clear();
        notificationActions.Clear();

        foreach (var action in mandatory)
            action();

        List<Exception>? errors = null;
        foreach (var notification in notifications)
        {
            try
            {
                notification();
            }
            catch (Exception error)
            {
                (errors ??= []).Add(error);
            }
        }

        GameTransactionManager.ThrowNotificationErrors(errors);
    }

    public void Rollback()
    {
        EnsureActive();
        State = GameTransactionState.RolledBack;
        Manager.UnregisterActive();
        if (parent is not null)
            parent.activeChildren--;
        pending.Clear();
        readVersions.Clear();
        changes.Clear();
        commitActions.Clear();
        notificationActions.Clear();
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

    private void ValidateNoConflicts()
    {
        foreach (var (target, versions) in readVersions)
        {
            foreach (var (key, observed) in versions)
            {
                if (Manager.GetPropertyVersion(target, key) != observed)
                    AbortConflict(target, key);
            }
        }

        foreach (var (target, values) in pending)
        {
            foreach (var key in values.Keys)
            {
                if (Manager.GetPropertyVersion(target, key) > baseVersion)
                    AbortConflict(target, key);
            }
        }
    }

    private void AbortConflict(IGameItem target, string key)
    {
        var objectId = Manager.GetObjectId(target);
        Rollback();
        throw new GameTransactionConflictException($"Transaction {Id} conflicted on '{objectId}.{key}'.");
    }

    private void ApplyAtomically()
    {
        var applied = new List<(IGameItem Target, string Key, bool Existed, object? Previous)>();
        try
        {
            foreach (var (target, values) in pending)
            {
                foreach (var (key, value) in values)
                {
                    var existed = TryReadCommitted(target, key, out var previous);
                    target.SetValue(key, value);
                    applied.Add((target, key, existed, previous));
                }
            }
        }
        catch
        {
            for (var i = applied.Count - 1; i >= 0; i--)
            {
                var entry = applied[i];
                if (entry.Existed)
                    entry.Target.SetValue(entry.Key, entry.Previous!);
                else if (entry.Target is GameItem gameItem)
                    gameItem.RemoveValue(entry.Key);
            }

            Rollback();
            throw;
        }
    }

    private static bool TryReadCommitted(IGameItem target, string key, out object? previous)
    {
        if (target is GameItem gameItem)
            return gameItem.TryGetValue(key, out previous);

        try
        {
            previous = target.GetValue(key);
            return true;
        }
        catch (KeyNotFoundException)
        {
            previous = null;
            return false;
        }
    }

    private bool TryReadPending(IGameItem target, string key, out object value)
    {
        if (pending.TryGetValue(target, out var values) && values.TryGetValue(key, out value!))
            return true;
        if (parent is not null)
            return parent.TryReadPending(target, key, out value);
        value = null!;
        return false;
    }

    private object ReadValue(IGameItem target, string key)
    {
        if (TryReadPending(target, key, out var value))
            return value;

        var version = Manager.GetPropertyVersion(target, key);
        var result = target.GetValue(key);
        GetOrCreateReads(target).TryAdd(key, version);
        return result;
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

    private Dictionary<string, long> GetOrCreateReads(IGameItem target)
    {
        if (!readVersions.TryGetValue(target, out var versions))
        {
            versions = new Dictionary<string, long>(StringComparer.Ordinal);
            readVersions[target] = versions;
        }

        return versions;
    }

    private void EnsureActive()
    {
        if (State != GameTransactionState.Active)
            throw new InvalidOperationException("The transaction is no longer active.");
    }
}

public sealed class GameTransactionManager
{
    public const int DefaultMaxChangeLogEntries = 256;

    private readonly ConditionalWeakTable<IGameItem, string> objectIds = new();
    private readonly ConditionalWeakTable<IGameItem, Dictionary<string, long>> propertyVersions = new();
    private long nextTransactionId;
    private long nextObjectId;
    private long commitSequence;
    private int activeTransactions;

    public GameTransactionManager(int maxChangeLogEntries = DefaultMaxChangeLogEntries)
    {
        ChangeLog = new GameTransactionLog(maxChangeLogEntries);
    }

    public GameTransactionLog ChangeLog { get; }
    public GameTransaction? Current { get; private set; }
    public long LastTransactionId => nextTransactionId;
    public bool HasActiveTransactions => activeTransactions > 0;
    internal long CommitSequence => commitSequence;

    public GameTransaction BeginTransaction() => new(this, parent: null, ++nextTransactionId, commitSequence);

    internal GameTransaction CreateNested(GameTransaction parent) => new(this, parent, ++nextTransactionId, commitSequence);

    internal void RegisterActive() => activeTransactions++;

    internal void UnregisterActive() => activeTransactions--;

    internal long GetPropertyVersion(IGameItem target, string key) =>
        propertyVersions.TryGetValue(target, out var versions) && versions.TryGetValue(key, out var version)
            ? version
            : 0L;

    internal void RecordCommittedVersions(Dictionary<IGameItem, Dictionary<string, object>> pending)
    {
        var version = ++commitSequence;
        foreach (var (target, values) in pending)
        {
            var versions = propertyVersions.GetValue(target, _ => new Dictionary<string, long>(StringComparer.Ordinal));
            foreach (var key in values.Keys)
                versions[key] = version;
        }
    }

    public int PruneChangeLog(long throughTransactionId) => ChangeLog.PruneThrough(throughTransactionId);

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

    internal TransactionState Capture(BattleScope scope, long afterTransactionId)
    {
        if (HasActiveTransactions)
            throw new InvalidOperationException("Cannot capture battle state while game transactions are active.");

        var entries = ChangeLog.Entries
            .Where(entry => entry.TransactionId > afterTransactionId && !scope.IsTransientProperty(entry.PropertyKey))
            .Select(entry => new TransactionChangeState(
                entry.TransactionId,
                entry.ObjectId,
                entry.PropertyKey,
                SerializedValue.FromProperty(scope, entry.PropertyKey, entry.NewValue)))
            .ToArray();
        return new TransactionState(nextTransactionId, commitSequence, entries);
    }

    internal void Restore(BattleScope scope, TransactionState state)
    {
        GameState.Require(state.LastTransactionId >= 0 && state.CommitSequence >= 0 && state.ChangeLog is not null,
            "Invalid transaction state.");
        GameState.Require(state.ChangeLog!.Length <= ChangeLog.MaxEntries,
            "Transaction change log exceeds the configured limit.");

        var restored = new List<GameTransactionChange>(state.ChangeLog.Length);
        foreach (var entry in state.ChangeLog)
        {
            GameState.Require(entry is not null && entry.TransactionId > 0 && entry.TransactionId <= state.LastTransactionId &&
                !string.IsNullOrWhiteSpace(entry.ObjectId) && !string.IsNullOrWhiteSpace(entry.PropertyKey) &&
                entry.NewValue is not null,
                "Invalid transaction change log entry.");
            restored.Add(new GameTransactionChange(
                entry!.TransactionId,
                entry.ObjectId,
                entry.PropertyKey,
                entry.NewValue!.ToProperty(scope, entry.PropertyKey)));
        }

        nextTransactionId = state.LastTransactionId;
        commitSequence = state.CommitSequence;
        ChangeLog.Restore(restored);
    }

    internal static void ThrowNotificationErrors(List<Exception>? errors)
    {
        if (errors is null)
            return;
        if (errors.Count == 1)
            ExceptionDispatchInfo.Capture(errors[0]).Throw();
        throw new AggregateException(errors);
    }
}
