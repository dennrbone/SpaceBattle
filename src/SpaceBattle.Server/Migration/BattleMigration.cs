using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using SpaceBattle.Core;
using SpaceBattle.WebSockets;

namespace SpaceBattle.Server;

internal sealed class BattleMigration : BackgroundService
{
    private const int CheckpointInterval = 128;
    private readonly ConcurrentDictionary<int, Slot> games = new();
    private readonly ConcurrentDictionary<Guid, TransferTicket> tickets = new();
    private readonly MigrationOptions options;
    private readonly ServerDescription description;
    private readonly BattleStore store;
    private readonly MigrationTransport transport;
    private readonly BattleScheduler scheduler;
    private readonly BattleAgentSnapshots snapshots;
    private readonly IReadOnlyDictionary<string, CollisionStrategyRegistration>? strategies;
    private readonly IReadOnlyDictionary<int, string> players;
    private readonly ILogger<BattleMigration> logger;

    internal BattleMigration(MigrationOptions options, ServerDescription description, BattleScheduler scheduler,
        BattleAgentSnapshots snapshots,
        IReadOnlyDictionary<int, string> players, IReadOnlyDictionary<string, CollisionStrategyRegistration>? strategies,
        ILogger<BattleMigration> logger)
    {
        this.options = options;
        this.description = description;
        this.scheduler = scheduler;
        this.snapshots = snapshots;
        this.players = players;
        this.strategies = strategies;
        this.logger = logger;
        store = new BattleStore(options.Directory, options.Node, description);
        transport = new MigrationTransport(options);
    }

    internal async Task LoadAsync()
    {
        foreach (var id in store.BattleIds())
        {
            var slot = games.GetOrAdd(id, _ => new Slot());
            try
            {
                var journal = store.Read(id);
                journal.Validate(id, options.Node);
                foreach (var entry in journal.Transfers)
                    Reserve(entry.Ticket);

                if (journal.Ownership is LocalOwnership.Owned or LocalOwnership.Preparing)
                    Validate(journal.Snapshot!, id);
                if (journal.Staged is { } stage)
                    Validate(stage.Snapshot, id);

                slot.Sequence = journal.ProgressSequence;
                slot.Journal = journal;
                if (journal.Ownership == LocalOwnership.Preparing)
                {
                    var ticket = Current(journal);
                    await SaveAsync(slot, journal.Change(ticket, TransferPhase.Aborted) with
                    {
                        Ownership = LocalOwnership.Owned,
                        CurrentTransfer = null
                    });
                }
                if (slot.Journal!.Ownership == LocalOwnership.Owned)
                    Activate(slot);
            }
            catch (Exception error) when (StorageOrSnapshotError(error) || error is InvalidOperationException)
            {
                slot.Unavailable = true;
                logger.LogError(ForLog(error), "Unable to load battle {BattleId}. Its file is preserved.", id);
            }
        }
    }

    internal async Task CreateAsync(int id, StartBattleRequest request, int capacity, TimeSpan? timeout)
    {
        if (id <= 0 || id >> MigrationOptions.LocalIdBits != options.Node)
            throw new InvalidOperationException("The battle ID belongs to another node's allocation range.");
        if (request.Player1Id == request.Player2Id || !players.ContainsKey(request.Player1Id) || !players.ContainsKey(request.Player2Id) ||
            request.Config?.InitialShips is not { } initialShips ||
            initialShips.Any(ship => ship is null || ship.PlayerId != request.Player1Id && ship.PlayerId != request.Player2Id))
            throw new InvalidDataException("The players must be provisioned on this node and own the initial ships.");

        var slot = games.GetOrAdd(id, _ => new Slot());
        await slot.Gate.WaitAsync();
        try
        {
            if (slot.Unavailable || slot.Journal is { Ownership: not LocalOwnership.Vacant })
                throw new InvalidOperationException("The battle ID is already allocated.");

            var journal = slot.Journal ?? BattleJournal.Empty(id);
            if (journal.Staged is not null)
                throw new InvalidOperationException("A transfer is staged for this ID.");

            var config = request.Config;
            if (strategies is not null)
            {
                var collisionRules = config.RuleConfigs?.GetValueOrDefault("Collisions.Ship");
                var keys = collisionRules is null ? [config.ShipCollisionRuleKey] :
                    JsonSerializer.Deserialize<string?[]>(collisionRules) ?? [];
                var matched = keys.OfType<string>().Distinct().Where(strategies.ContainsKey)
                    .ToDictionary(key => key, key => strategies[key], StringComparer.Ordinal);
                config = config with
                {
                    VersionedCollisionStrategies = matched.Count > 0 ? matched : null
                };
            }
            var state = GameState.Create(id, request.Player1Id, request.Player2Id,
                new Battle(scheduler.ScopeParent, config), capacity, timeout) with
            {
                Player1Login = players[request.Player1Id],
                Player2Login = players[request.Player2Id]
            };
            Validate(state, id);
            await SaveAsync(slot, journal with { Ownership = LocalOwnership.Owned, Snapshot = state });
            Activate(slot);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    internal bool IsRegistered(int id) => games.TryGetValue(id, out var slot) &&
        (slot.Unavailable || slot.Journal is { Ownership: not LocalOwnership.Vacant } or { Staged: not null });

    internal async Task<GameState> CheckpointAsync(int id)
    {
        var slot = GetSlot(id);
        await slot.Gate.WaitAsync();
        try
        {
            var journal = RequireJournal(slot);
            if (journal.Ownership != LocalOwnership.Owned || slot.Game is not { } game)
                throw new InvalidOperationException("This node does not own the battle.");

            await game.FreezeAsync();
            try
            {
                var state = game.CaptureState();
                Validate(state, id);
                await SaveCheckpointAsync(slot, journal with { Snapshot = state });
                return state;
            }
            finally
            {
                game.Resume();
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    internal async Task<(ReplyReceipt Receipt, int? ExpectedStep)> ReceiveAsync(int id, int player, int step,
        Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        if (!games.TryGetValue(id, out var slot))
            return (ReplyReceipt.UnknownBattle, null);

        if (!await slot.Gate.WaitAsync(TimeSpan.FromMilliseconds(100)))
            return (ReplyReceipt.RetryLater, null);
        try
        {
            var journal = slot.Journal;
            if (slot.Unavailable || journal is not { Ownership: LocalOwnership.Owned or LocalOwnership.Preparing } ||
                slot.Game is not { } game)
                return (ReplyReceipt.RetryLater, null);

            await game.FreezeAsync();
            try
            {
                return await game.ReceiveAtBoundaryAsync(player, step, messageId, orders,
                    progress => PersistProgressAsync(slot, progress));
            }
            finally
            {
                if (journal.Ownership == LocalOwnership.Owned)
                    game.Resume();
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    internal Uri? GetReconnectAddress(int id, int playerId)
    {
        if (!games.TryGetValue(id, out var slot) || slot.Unavailable ||
            slot.Journal is not { Ownership: LocalOwnership.Forwarded } journal)
            return null;

        var state = journal.Snapshot!;
        if (!players.TryGetValue(playerId, out var login) || !(
                playerId == state.Player1Id && login == state.Player1Login ||
                playerId == state.Player2Id && login == state.Player2Login))
            return null;

        var peer = options.Peers[Current(journal).Target].AgentAddress;
        return new UriBuilder(peer)
        {
            Scheme = peer.Scheme == "https" ? "wss" : "ws",
            Path = $"/ws/battles/{id}"
        }.Uri;
    }

    internal MigrationResult? GetStatus(int id, Guid transferId) =>
        games.TryGetValue(id, out var slot) && !slot.Unavailable && slot.Journal?.Find(transferId) is { } entry
            ? new MigrationResult(entry.Ticket, entry.Phase) : null;

    internal async Task<MigrationResult> MoveAsync(int id, MoveBattleRequest request)
    {
        if (request.TransferId == Guid.Empty || !options.Peers.ContainsKey(request.Target))
            throw new InvalidDataException("A valid transfer ID and configured target are required.");
        var slot = GetSlot(id);
        TransferTicket ticket;
        GameState? initial = null;
        long? pausedAt = null;
        await slot.Gate.WaitAsync();
        try
        {
            var journal = RequireJournal(slot);
            if (journal.Find(request.TransferId) is { } prior)
            {
                if (prior.Ticket.Source != options.Node || prior.Ticket.Target != request.Target)
                    throw new InvalidOperationException("The transfer ID belongs to another operation.");
                ticket = prior.Ticket;
                if (prior.Phase != TransferPhase.Released)
                    return new MigrationResult(ticket, prior.Phase);
            }
            else
            {
                if (journal.Ownership != LocalOwnership.Owned || slot.Game is not { } game)
                    throw new InvalidOperationException("This node does not own the battle.");
                ticket = new TransferTicket(request.TransferId, id, options.Node, request.Target, checked(journal.Epoch + 1));
                Reserve(ticket);
                await game.FreezeAsync();
                pausedAt = Stopwatch.GetTimestamp();
                try
                {
                    initial = game.CaptureState();
                    Validate(initial, id);
                    await SaveCheckpointAsync(slot, journal.Change(ticket, TransferPhase.Preparing) with
                    {
                        Ownership = LocalOwnership.Preparing,
                        CurrentTransfer = ticket.TransferId,
                        Snapshot = initial
                    });
                }
                catch
                {
                    game.Resume();
                    throw;
                }
            }
        }
        finally
        {
            slot.Gate.Release();
        }

        if (initial is not null)
        {
            try
            {
                var staged = await transport.SendAsync("stage", ticket, new TransferOffer(ticket, initial, description));
                if (staged!.Phase != TransferPhase.Staged)
                    throw new InvalidOperationException("The target did not stage the battle.");
                await ReleaseAsync(slot, ticket, initial);
            }
            catch (Exception error) when (PeerError(error) || StorageOrSnapshotError(error) || error is InvalidOperationException)
            {
                logger.LogWarning(ForLog(error), "Transfer {TransferId} could not reach the ownership boundary.", ticket.TransferId);
                await AbortSourceAsync(slot, ticket);
            }
        }

        await ConfirmAsync(slot, ticket);
        var result = GetStatus(id, ticket.TransferId)!;
        return result.Phase == TransferPhase.Aborted || pausedAt is null ? result :
            result with { PauseMilliseconds = Stopwatch.GetElapsedTime(pausedAt.Value).TotalMilliseconds };
    }

    private async Task ReleaseAsync(Slot slot, TransferTicket ticket, GameState initial)
    {
        await slot.Gate.WaitAsync();
        try
        {
            var journal = RequireJournal(slot);
            var game = slot.Game ?? throw new InvalidOperationException("The scheduler no longer owns this battle.");
            // The slot gate excludes admission until the durable fence is written and the live route is removed.
            var final = game.CaptureState();
            Validate(final, ticket.BattleId);
            ValidateFinal(initial, final);
            await SaveCheckpointAsync(slot, journal.Change(ticket, TransferPhase.Released, sourceDescription: description) with
            {
                Ownership = LocalOwnership.Released,
                Epoch = ticket.Epoch,
                Snapshot = final
            });
            scheduler.Relinquish(ticket.BattleId, game);
            slot.Game = null;
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private Task AbortSourceAsync(Slot slot, TransferTicket ticket) =>
        ChangeCurrentTransferAsync(slot, ticket, LocalOwnership.Preparing, async journal =>
        {
            try
            {
                await SaveAsync(slot, journal.Change(ticket, TransferPhase.Aborted) with
                {
                    Ownership = LocalOwnership.Owned,
                    CurrentTransfer = null
                });
            }
            catch (Exception error) when (StorageOrSnapshotError(error))
            {
                slot.Rollback = ticket;
                throw;
            }
            slot.Rollback = null;
            slot.Game?.Resume();
        });

    private static bool IsCurrentTransfer(BattleJournal journal, TransferTicket ticket, LocalOwnership ownership) =>
        journal.Ownership == ownership && Nullable.Equals(journal.CurrentTransfer, ticket.TransferId);

    private async Task ChangeCurrentTransferAsync(Slot slot, TransferTicket ticket, LocalOwnership ownership,
        Func<BattleJournal, Task> change)
    {
        await slot.Gate.WaitAsync();
        try
        {
            var journal = RequireJournal(slot);
            if (IsCurrentTransfer(journal, ticket, ownership))
                await change(journal);
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private async Task ConfirmAsync(Slot slot, TransferTicket ticket)
    {
        await slot.Confirmation.WaitAsync();
        try
        {
            var journal = RequireJournal(slot);
            if (!IsCurrentTransfer(journal, ticket, LocalOwnership.Released))
                return;
            var final = journal.Snapshot!;
            try
            {
                var remote = await transport.SendAsync("status", ticket);
                if (remote?.Phase == TransferPhase.Staged)
                {
                    // Replay the original offer metadata even after reconfiguration or a legacy restart.
                    var source = journal.Find(ticket.TransferId)!.SourceDescription;
                    remote = await transport.SendAsync("commit", ticket, new TransferOffer(ticket, final, source));
                }
                if (remote?.Phase != TransferPhase.Committed)
                    return;

                await ChangeCurrentTransferAsync(slot, ticket, LocalOwnership.Released, async current =>
                {
                    await SaveAsync(slot, current.Change(ticket, TransferPhase.Committed) with { Ownership = LocalOwnership.Forwarded });
                    var address = GetReconnectAddress(ticket.BattleId, final.Player1Id)!;
                    snapshots.NotifyMoved(ticket.BattleId, final.Player1Id, final.Player2Id, address);
                });
            }
            catch (Exception error) when (PeerError(error) || StorageOrSnapshotError(error))
            {
                logger.LogWarning(error, "Transfer {TransferId} is fenced pending target confirmation.", ticket.TransferId);
            }
        }
        finally
        {
            slot.Confirmation.Release();
        }
    }

    internal async Task<MigrationResult?> IncomingAsync(string operation, TransferTicket ticket, GameState? state,
        ServerDescription? source = null)
    {
        if (ticket.BattleId <= 0 || ticket.TransferId == Guid.Empty || ticket.Target != options.Node ||
            ticket.Epoch <= 0 || !options.Peers.ContainsKey(ticket.Source))
            throw new InvalidDataException("Invalid transfer ticket.");
        source?.Validate(ticket.Source);

        if (operation == "status")
        {
            var status = GetStatus(ticket.BattleId, ticket.TransferId);
            if (status is not null && status.Ticket != ticket)
                throw new InvalidOperationException("The transfer ticket conflicts with the journal.");
            return status;
        }

        var slot = games.GetOrAdd(ticket.BattleId, _ => new Slot());
        await slot.Gate.WaitAsync();
        try
        {
            if (slot.Unavailable)
                throw new InvalidOperationException("The local journal is unavailable.");
            var journal = slot.Journal ?? BattleJournal.Empty(ticket.BattleId);
            Reserve(ticket);
            if (journal.Find(ticket.TransferId) is { } prior)
            {
                if (prior.Phase == TransferPhase.Committed && operation != "abort" && prior.SourceDescription != source)
                    throw new InvalidDataException("The committed server description differs from the offer.");
                if (prior.Phase is TransferPhase.Committed or TransferPhase.Aborted)
                    return new MigrationResult(ticket, prior.Phase);
                if (operation == "stage")
                {
                    var previous = journal.Staged!;
                    if (previous.SourceDescription != source || !SameSnapshot(previous.Snapshot, state!))
                        throw new InvalidDataException("The repeated offer differs from the staged transfer.");
                    return new MigrationResult(ticket, prior.Phase);
                }
            }

            switch (operation)
            {
                case "stage":
                    if (journal.Staged is not null || journal.Ownership is LocalOwnership.Owned or LocalOwnership.Preparing ||
                        ticket.Epoch <= journal.Epoch || journal.Ownership == LocalOwnership.Vacant && ticket.Epoch == 1 &&
                        ticket.BattleId >> MigrationOptions.LocalIdBits != ticket.Source)
                        throw new InvalidOperationException("A local owner, reservation, or newer epoch already exists.");
                    Validate(state!, ticket.BattleId);
                    await SaveAsync(slot, journal.Change(ticket, TransferPhase.Staged) with
                    {
                        Staged = new TransferOffer(ticket, state!, source)
                    });
                    return new MigrationResult(ticket, TransferPhase.Staged);

                case "commit":
                    if (journal.Staged is not { } staged || staged.Ticket != ticket)
                        throw new InvalidOperationException("The transfer is not staged.");
                    if (staged.SourceDescription != source)
                        throw new InvalidDataException("The server description changed after staging.");
                    Validate(state!, ticket.BattleId);
                    ValidateFinal(staged.Snapshot, state!);
                    if (journal.Ownership == LocalOwnership.Released)
                    {
                        // A subsequent handoff is possible only after the previous target committed.
                        journal = journal.Change(Current(journal), TransferPhase.Committed);
                    }
                    await SaveCheckpointAsync(slot, journal.Change(ticket, TransferPhase.Committed, sourceDescription: source) with
                    {
                        Ownership = LocalOwnership.Owned,
                        CurrentTransfer = null,
                        Epoch = ticket.Epoch,
                        Snapshot = state,
                        Staged = null
                    });
                    Activate(slot);
                    return new MigrationResult(ticket, TransferPhase.Committed);

                case "abort":
                    await SaveAsync(slot, journal.Change(ticket, TransferPhase.Aborted) with
                    {
                        Staged = journal.Staged?.Ticket == ticket ? null : journal.Staged
                    });
                    return new MigrationResult(ticket, TransferPhase.Aborted);

                default:
                    throw new InvalidOperationException("Unknown transfer operation.");
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    internal static void ValidateFinal(GameState initial, GameState final)
    {
        // While frozen, the only changes allowed between stage and commit are admissions.
        if (initial.BattleId != final.BattleId || initial.Player1Id != final.Player1Id || initial.Player2Id != final.Player2Id ||
            final.Accepted.Length < initial.Accepted.Length || final.Incoming.Length < initial.Incoming.Length)
            throw new InvalidDataException("The final snapshot does not match the staged battle.");

        var added = final.Accepted.AsSpan(initial.Accepted.Length).ToArray();
        if (added.Length != final.Incoming.Length - initial.Incoming.Length ||
            added.Any(packet => packet.ReplyToStep != initial.OpenRequest?.Snapshot.Step) ||
            !final.Cycle.RepliedPlayers.SequenceEqual(initial.Cycle.RepliedPlayers.Concat(added.Select(packet => packet.PlayerId))) ||
            final.WaitRemaining != (final.Cycle.RepliedPlayers.Length == 2 ? null : initial.WaitRemaining))
            throw new InvalidDataException("The final admission buffer does not match the staged battle.");

        var normalized = final with
        {
            Accepted = final.Accepted[..initial.Accepted.Length],
            Incoming = final.Incoming[..initial.Incoming.Length],
            Cycle = final.Cycle with { RepliedPlayers = initial.Cycle.RepliedPlayers },
            WaitRemaining = initial.WaitRemaining
        };
        if (!SameSnapshot(initial, normalized))
            throw new InvalidDataException("Battle state changed while preparing the transfer.");
    }

    private static bool SameSnapshot(GameState first, GameState second) =>
        JsonSerializer.SerializeToUtf8Bytes(first, BattleStore.Json)
            .AsSpan().SequenceEqual(JsonSerializer.SerializeToUtf8Bytes(second, BattleStore.Json));

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMilliseconds(250));
        // This method owns the timer. Cancellation ends the loop before disposal.
        while (true)
        {
            await timer.WaitForNextTickAsync(stoppingToken);
            var pending = games.Values.Where(slot => !slot.Unavailable && slot.Journal is { } journal &&
                (slot.Rollback is not null || journal.Ownership == LocalOwnership.Released ||
                    journal.Transfers.Any(NeedsAbort) || NeedsCheckpoint(slot, journal))).Select(ReconcileAsync);
            await Task.WhenAll(pending);
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        await Task.WhenAll(games.Values.Select(SuspendAsync));
    }

    private async Task SuspendAsync(Slot slot)
    {
        await slot.Gate.WaitAsync();
        try
        {
            if (slot.Game is not { } game || slot.Journal is not { } journal)
                return;
            await game.FreezeAsync();
            try
            {
                if (journal.Ownership == LocalOwnership.Owned && !game.PersistenceBlocked)
                    await SaveCheckpointAsync(slot, journal with { Snapshot = game.CaptureState() });
            }
            catch (Exception error) when (StorageOrSnapshotError(error))
            {
                logger.LogWarning(ForLog(error), "Unable to checkpoint battle {BattleId} at shutdown.", journal.BattleId);
            }
            finally
            {
                scheduler.Relinquish(journal.BattleId, game);
                slot.Game = null;
            }
        }
        finally
        {
            slot.Gate.Release();
        }
    }

    private static bool NeedsCheckpoint(Slot slot, BattleJournal journal) =>
        slot.Game is { PersistenceBlocked: false } && journal.Ownership == LocalOwnership.Owned &&
        Volatile.Read(ref slot.Sequence) - journal.ProgressSequence >= CheckpointInterval;

    private async Task ReconcileAsync(Slot slot)
    {
        if (slot.Rollback is { } rollback)
        {
            try
            {
                await AbortSourceAsync(slot, rollback);
            }
            catch (Exception error) when (StorageOrSnapshotError(error))
            {
                logger.LogWarning(error, "Awaiting a writable journal for transfer {TransferId}.", rollback.TransferId);
            }
        }

        var journal = slot.Journal!;
        if (NeedsCheckpoint(slot, journal))
        {
            try
            {
                await CheckpointAsync(journal.BattleId);
            }
            catch (Exception error) when (StorageOrSnapshotError(error) || error is InvalidOperationException)
            {
                logger.LogDebug(ForLog(error), "Unable to compact progress for battle {BattleId}.", journal.BattleId);
            }
        }
        if (journal.Ownership == LocalOwnership.Released)
            await ConfirmAsync(slot, Current(journal));
        foreach (var entry in journal.Transfers.Where(NeedsAbort))
        {
            try
            {
                var remote = await transport.SendAsync("abort", entry.Ticket);
                if (remote!.Phase != TransferPhase.Aborted)
                    continue;

                await slot.Gate.WaitAsync();
                try
                {
                    var current = RequireJournal(slot);
                    await SaveAsync(slot, current.Change(entry.Ticket, TransferPhase.Aborted, abortDelivered: true));
                }
                finally
                {
                    slot.Gate.Release();
                }
            }
            catch (Exception error) when (PeerError(error) || StorageOrSnapshotError(error))
            {
                logger.LogDebug(error, "Awaiting abort acknowledgement for transfer {TransferId}.", entry.Ticket.TransferId);
            }
        }
    }

    private bool NeedsAbort(TransferEntry entry) => entry.Ticket.Source == options.Node &&
        entry.Phase == TransferPhase.Aborted && !entry.AbortDelivered && options.Peers.ContainsKey(entry.Ticket.Target);

    private void Activate(Slot slot)
    {
        var state = slot.Journal!.Snapshot!;
        var battleId = state.BattleId;
        slot.Game = scheduler.RestoreBattle(state, null, progress => PersistProgressAsync(slot, progress), strategies);
        slot.Game.ReportSerializationFailure = (step, reason, retry) =>
        {
            if (retry)
                logger.LogWarning("Battle {BattleId} step {Step} serialization failed. Retry pending. {Reason}",
                    battleId, step, reason);
            else
                logger.LogError("Battle {BattleId} step {Step} suspended. Fix serialization and restart. {Reason}",
                    battleId, step, reason);
        };
        if (state.OpenRequest is { } open)
            snapshots.Enqueue(open);
        slot.Game.Resume();
    }

    private void Validate(GameState state, int id)
    {
        if (state is null || state.BattleId != id || !players.TryGetValue(state.Player1Id, out var first) ||
            !players.TryGetValue(state.Player2Id, out var second) || state.Player1Login != first || state.Player2Login != second)
            throw new InvalidDataException("The battle ID or player mapping is incompatible with this server.");
        state.Validate(strategies, scheduler.ScopeParent);
    }

    private void Reserve(TransferTicket ticket)
    {
        if (tickets.GetOrAdd(ticket.TransferId, ticket) != ticket)
            throw new InvalidOperationException("The transfer ID is already reserved for a different operation.");
    }

    internal long BytesWritten => store.BytesWritten;

    private async Task<bool> PersistProgressAsync(Slot slot, BattleProgress progress)
    {
        // A proxy writing from its worker boundary holds execution until the write returns.
        // Ownership operations wait for that boundary before changing the checkpoint or epoch.
        var journal = slot.Journal!;
        var sequence = checked(slot.Sequence + 1);
        try
        {
            await store.AppendAsync(journal.BattleId, journal.Epoch, sequence, progress).ConfigureAwait(false);
            Volatile.Write(ref slot.Sequence, sequence);
            slot.WriteFailed = false;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            if (!slot.WriteFailed)
                logger.LogWarning(error, "Unable to persist progress {Sequence} for battle {BattleId}. Retry pending.",
                    sequence, journal.BattleId);
            slot.WriteFailed = true;
            return false;
        }
    }

    private async Task SaveCheckpointAsync(Slot slot, BattleJournal journal)
    {
        var checkpoint = journal with { ProgressSequence = slot.Sequence };
        await SaveAsync(slot, checkpoint);
        if (slot.Game is { } game)
            game.CheckpointSaved(checkpoint.Snapshot!);
        try
        {
            store.Prune(journal.BattleId, checkpoint.ProgressSequence);
        }
        catch (Exception error) when (StorageOrSnapshotError(error))
        {
            logger.LogDebug(error, "Unable to remove covered progress records for battle {BattleId}.", journal.BattleId);
        }
    }

    private async Task SaveAsync(Slot slot, BattleJournal journal)
    {
        await store.WriteAsync(journal).ConfigureAwait(false);
        slot.Journal = journal;
    }

    private Slot GetSlot(int id) =>
        games.TryGetValue(id, out var slot) ? slot : throw new KeyNotFoundException("Battle not found.");

    private static BattleJournal RequireJournal(Slot slot) =>
        !slot.Unavailable && slot.Journal is { } journal ? journal :
            throw new InvalidOperationException("The local journal is unavailable.");

    private static TransferTicket Current(BattleJournal journal) => journal.Find(journal.CurrentTransfer!.Value)!.Ticket;

    internal static bool StorageOrSnapshotError(Exception error) => error is IOException or InvalidDataException or UnauthorizedAccessException or
        JsonException or ArgumentException or FormatException or KeyNotFoundException or NullReferenceException;

    // Keep the property diagnostic, never the nested exception supplied by a codec.
    private static Exception ForLog(Exception error) =>
        error is InvalidDataException ? new InvalidDataException(error.Message) : error;

    private static bool PeerError(Exception error) => error is HttpRequestException or OperationCanceledException or KeyNotFoundException;

    public override void Dispose()
    {
        base.Dispose();
        transport.Dispose();
        store.Dispose();
    }

    private sealed class Slot
    {
        internal readonly SemaphoreSlim Gate = new(1, 1);
        internal readonly SemaphoreSlim Confirmation = new(1, 1);
        internal volatile BattleJournal? Journal;
        internal long Sequence;
        internal bool WriteFailed;
        internal volatile bool Unavailable;
        internal volatile TransferTicket? Rollback;
        internal GameProxy? Game;
    }
}
