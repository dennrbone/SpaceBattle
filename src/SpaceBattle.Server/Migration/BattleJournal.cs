using System.Security.Cryptography;
using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal enum LocalOwnership { Vacant, Owned, Preparing, Released, Forwarded }
internal enum TransferPhase { Preparing, Staged, Released, Committed, Aborted }

internal sealed record TransferTicket(Guid TransferId, int BattleId, int Source, int Target, long Epoch);

internal sealed record TransferEntry(TransferTicket Ticket, TransferPhase Phase, bool AbortDelivered = false);

internal sealed record BattleJournal(int Version, int BattleId, long Epoch, LocalOwnership Ownership,
    Guid? CurrentTransfer, GameState? Snapshot, TransferEntry[] Transfers, TransferOffer? Staged)
{
    internal const int CurrentVersion = 1;

    internal static BattleJournal Empty(int battleId) => new(CurrentVersion, battleId, 0, LocalOwnership.Vacant, null, null, [], null);

    internal TransferEntry? Find(Guid id) => Array.Find(Transfers, entry => entry.Ticket.TransferId == id);

    internal BattleJournal Change(TransferTicket ticket, TransferPhase phase, bool abortDelivered = false) => this with
    {
        Transfers = [.. Transfers.Where(entry => entry.Ticket.TransferId != ticket.TransferId),
            new TransferEntry(ticket, phase, abortDelivered)]
    };

    internal void Validate(int id, int node)
    {
        if (Version != CurrentVersion || BattleId != id || BattleId <= 0 || Epoch < 0 ||
            !Enum.IsDefined(Ownership) || Transfers is null ||
            (Ownership == LocalOwnership.Vacant) != (Snapshot is null) ||
            Snapshot is not null && Snapshot.BattleId != id)
            throw new InvalidDataException("Invalid ownership journal.");

        var ids = new HashSet<Guid>();
        foreach (var entry in Transfers)
        {
            if (entry?.Ticket is not { } ticket || ticket.BattleId != id || ticket.TransferId == Guid.Empty ||
                ticket.Epoch <= 0 || ticket.Source == ticket.Target || (ticket.Source != node && ticket.Target != node) ||
                !Enum.IsDefined(entry.Phase) || !ids.Add(ticket.TransferId))
                throw new InvalidDataException("Invalid transfer history.");
        }

        if (Staged is { } stage && (stage.Ticket is null || stage.Snapshot is null || stage.Snapshot.BattleId != id ||
            stage.Ticket.Target != node || stage.Ticket.Epoch <= Epoch ||
            Find(stage.Ticket.TransferId) is not { Phase: TransferPhase.Staged } pending || pending.Ticket != stage.Ticket ||
            Ownership is LocalOwnership.Owned or LocalOwnership.Preparing))
            throw new InvalidDataException("Invalid staged transfer.");

        if (Ownership is LocalOwnership.Owned or LocalOwnership.Vacant)
        {
            if (CurrentTransfer is not null)
                throw new InvalidDataException("Unexpected current transfer.");
            return;
        }

        var current = CurrentTransfer is Guid transferId ? Find(transferId) : null;
        var expected = Ownership switch
        {
            LocalOwnership.Preparing => TransferPhase.Preparing,
            LocalOwnership.Released => TransferPhase.Released,
            _ => TransferPhase.Committed
        };
        if (current is null || current.Phase != expected || current.Ticket.Source != node ||
            current.Ticket.Epoch != Epoch + (Ownership == LocalOwnership.Preparing ? 1 : 0))
            throw new InvalidDataException("Current transfer disagrees with ownership.");
    }
}

internal sealed record TransferOffer(TransferTicket Ticket, GameState Snapshot);
internal sealed record MoveBattleRequest(int Target, Guid TransferId);
internal sealed record StartBattleRequest(int Player1Id, int Player2Id, BattleConfig Config);
internal sealed record MigrationResult(TransferTicket Ticket, TransferPhase Phase, double? PauseMilliseconds = null);

internal sealed class BattleStore : IDisposable
{
    private readonly string directory;
    private readonly FileStream lease;

    internal BattleStore(string directory, int node)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        lease = new FileStream(Path.Combine(this.directory, "node.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var reader = new StreamReader(lease, leaveOpen: true);
            var identity = reader.ReadToEnd();
            if (identity.Length == 0)
            {
                var data = System.Text.Encoding.UTF8.GetBytes(node.ToString(System.Globalization.CultureInfo.InvariantCulture));
                lease.Write(data);
                lease.Flush(flushToDisk: true);
            }
            else if (identity != node.ToString(System.Globalization.CultureInfo.InvariantCulture))
                throw new InvalidOperationException("The state directory belongs to another node.");
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    internal IEnumerable<int> BattleIds() => Directory.EnumerateFiles(directory, "*.json")
        .Select(path => int.TryParse(Path.GetFileNameWithoutExtension(path), out var id) ? id : 0).Where(id => id > 0);

    internal BattleJournal Read(int id)
    {
        var file = JsonSerializer.Deserialize<StoredBattle>(File.ReadAllBytes(PathFor(id)), Json)
            ?? throw new InvalidDataException("Empty battle file.");
        if (file.Content is null || !string.Equals(file.Sha256, Convert.ToHexString(SHA256.HashData(file.Content)),
                StringComparison.Ordinal))
            throw new InvalidDataException("Battle file checksum mismatch.");
        return JsonSerializer.Deserialize<BattleJournal>(file.Content, Json)
            ?? throw new InvalidDataException("Empty battle journal.");
    }

    internal async Task WriteAsync(BattleJournal journal)
    {
        var path = PathFor(journal.BattleId);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        var content = JsonSerializer.SerializeToUtf8Bytes(journal, Json);
        var envelope = new StoredBattle(Convert.ToHexString(SHA256.HashData(content)), content);
        try
        {
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                bufferSize: 4096, useAsync: true))
            {
                await JsonSerializer.SerializeAsync(stream, envelope, Json).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            File.Move(temporary, path, overwrite: true);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    private string PathFor(int id) => Path.Combine(directory, $"{id}.json");

    // Store the exact snapshot JSON as base64 so the checksum is independent of parsing and reformatting.
    internal static JsonSerializerOptions Json => GameState.Json;
    private sealed record StoredBattle(string Sha256, byte[] Content);

    public void Dispose() => lease.Dispose();
}
