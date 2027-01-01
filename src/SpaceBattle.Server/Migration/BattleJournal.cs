using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal enum LocalOwnership { Vacant, Owned, Preparing, Released, Forwarded }
internal enum TransferPhase { Preparing, Staged, Released, Committed, Aborted }

internal sealed record TransferTicket(Guid TransferId, int BattleId, int Source, int Target, long Epoch);

internal sealed record TransferEntry(TransferTicket Ticket, TransferPhase Phase, bool AbortDelivered = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServerDescription? SourceDescription = null);

internal sealed record BattleJournal(int Version, int BattleId, long Epoch, LocalOwnership Ownership,
    Guid? CurrentTransfer, GameState? Snapshot, TransferEntry[] Transfers, TransferOffer? Staged, long ProgressSequence = 0)
{
    internal const int CurrentVersion = 1;

    internal static BattleJournal Empty(int battleId) => new(CurrentVersion, battleId, 0, LocalOwnership.Vacant, null, null, [], null);

    internal TransferEntry? Find(Guid id) => Array.Find(Transfers, entry => entry.Ticket.TransferId == id);

    internal BattleJournal Change(TransferTicket ticket, TransferPhase phase, bool abortDelivered = false,
        ServerDescription? sourceDescription = null) => this with
    {
        Transfers = [.. Transfers.Where(entry => entry.Ticket.TransferId != ticket.TransferId),
            new TransferEntry(ticket, phase, abortDelivered, sourceDescription)]
    };

    internal void Validate(int id, int node)
    {
        if (Version != CurrentVersion || BattleId != id || BattleId <= 0 || Epoch < 0 || ProgressSequence < 0 ||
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
            if (entry.Phase == TransferPhase.Staged && Staged is null)
                throw new InvalidDataException("Missing staged transfer offer.");
            entry.SourceDescription?.Validate(ticket.Source);
        }

        if (Staged is { } stage && (stage.Ticket is null || stage.Snapshot is null || stage.Snapshot.BattleId != id ||
            stage.Ticket.Target != node || stage.Ticket.Epoch <= Epoch ||
            Find(stage.Ticket.TransferId) is not { Phase: TransferPhase.Staged } pending || pending.Ticket != stage.Ticket ||
            Ownership is LocalOwnership.Owned or LocalOwnership.Preparing))
            throw new InvalidDataException("Invalid staged transfer.");
        Staged?.SourceDescription?.Validate(Staged.Ticket.Source);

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

internal sealed record TransferOffer(TransferTicket Ticket, GameState Snapshot,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ServerDescription? SourceDescription = null);
internal sealed record MoveBattleRequest(int Target, Guid TransferId);
internal sealed record StartBattleRequest(int Player1Id, int Player2Id, BattleConfig Config);
internal sealed record MigrationResult(TransferTicket Ticket, TransferPhase Phase, double? PauseMilliseconds = null);

internal sealed class BattleStore : IDisposable
{
    private readonly string directory;
    private readonly FileStream lease;
    private long bytesWritten;

    internal long BytesWritten => Interlocked.Read(ref bytesWritten);

    internal BattleStore(string directory, int node, ServerDescription? description = null)
    {
        this.directory = Path.GetFullPath(directory);
        Directory.CreateDirectory(this.directory);
        lease = new FileStream(Path.Combine(this.directory, "node.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        try
        {
            using var reader = new StreamReader(lease, leaveOpen: true);
            var identity = reader.ReadToEnd();
            var expected = node.ToString(System.Globalization.CultureInfo.InvariantCulture);
            if (identity.Length != 0 && identity != expected)
                throw new InvalidOperationException("The state directory belongs to another node.");

            if (description is not null)
                UpdateDescription(node, description);
            if (identity.Length == 0)
            {
                var data = System.Text.Encoding.UTF8.GetBytes(expected);
                lease.Write(data);
                lease.Flush(flushToDisk: true);
            }
        }
        catch
        {
            lease.Dispose();
            throw;
        }
    }

    private void UpdateDescription(int node, ServerDescription current)
    {
        current.Validate(node);
        var path = Path.Combine(directory, "server.json");
        ServerDescription? saved;
        try
        {
            saved = JsonSerializer.Deserialize<ServerDescription>(File.ReadAllBytes(path), Json)
                ?? throw new InvalidDataException("Empty server.json.");
            saved.Validate(node);
        }
        catch (FileNotFoundException)
        {
            // Legacy or new directory. Never replace a file we have not read.
            saved = null;
        }
        catch (JsonException)
        {
            throw new InvalidDataException("Malformed server.json. Check the server description fields.");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Unable to read server.json.");
        }

        if (saved == current)
            return;
        try
        {
            WriteAtomicallyAsync(path, path + $".{Guid.NewGuid():N}.tmp",
                stream => JsonSerializer.SerializeAsync(stream, current, Json), overwrite: saved is not null)
                .GetAwaiter().GetResult();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Unable to write server.json.");
        }
    }

    // Only numeric names are battle journals. In particular, never open server.json as a checkpoint.
    internal IEnumerable<int> BattleIds() => Directory.EnumerateFiles(directory, "*.json")
        .Select(path => int.TryParse(Path.GetFileNameWithoutExtension(path), out var id) ? id : 0).Where(id => id > 0);

    internal BattleJournal Read(int id)
    {
        var journal = ReadFile<BattleJournal>(PathFor(id));
        foreach (var (sequence, path) in Records(id))
        {
            if (sequence <= journal.ProgressSequence)
                continue;
            if (sequence != checked(journal.ProgressSequence + 1) ||
                journal.Ownership is not (LocalOwnership.Owned or LocalOwnership.Preparing) ||
                journal.Snapshot is null)
                throw new InvalidDataException("Progress does not follow the ownership checkpoint.");

            var stored = ReadFile<ProgressRecord>(path);
            if (stored.Version != 1 || stored.BattleId != id || stored.Epoch != journal.Epoch ||
                stored.Sequence != sequence || stored.Progress is null)
                throw new InvalidDataException("Invalid progress record.");
            journal = journal with { Snapshot = stored.Progress.Apply(journal.Snapshot), ProgressSequence = sequence };
        }
        return journal;
    }

    private static T ReadFile<T>(string path) where T : class
    {
        var file = JsonSerializer.Deserialize<StoredBattle>(File.ReadAllBytes(path), Json)
            ?? throw new InvalidDataException("Empty battle file.");
        if (file.Content is null || !string.Equals(file.Sha256, Convert.ToHexString(SHA256.HashData(file.Content)),
                StringComparison.Ordinal))
            throw new InvalidDataException("Battle file checksum mismatch.");
        return JsonSerializer.Deserialize<T>(file.Content, Json)
            ?? throw new InvalidDataException("Empty battle journal.");
    }

    internal Task WriteAsync(BattleJournal journal) => WriteFileAsync(PathFor(journal.BattleId), journal, overwrite: true);

    internal Task AppendAsync(int id, long epoch, long sequence, BattleProgress progress)
    {
        var path = ProgressDirectory(id);
        Directory.CreateDirectory(path);
        return WriteFileAsync(Path.Combine(path, $"{sequence}.json"),
            new ProgressRecord(1, id, epoch, sequence, progress), overwrite: false);
    }

    // Deleting covered records is safe only after replacing the checkpoint.
    internal void Prune(int id, long through)
    {
        foreach (var (sequence, path) in Records(id))
        {
            if (sequence <= through)
                File.Delete(path);
        }
    }

    private IEnumerable<(long Sequence, string Path)> Records(int id)
    {
        var path = ProgressDirectory(id);
        // Missing directories are normal for a freshly created or legacy checkpoint.
        // Enumeration errors from an existing directory must prevent recovery.
        string[] paths;
        try
        {
            paths = Directory.GetFiles(path, "*.json");
        }
        catch (DirectoryNotFoundException) when (!File.Exists(path))
        {
            return [];
        }
        return paths.Select(file => (ReadSequence(file), file)).OrderBy(record => record.Item1);
    }

    private static long ReadSequence(string file)
    {
        if (!long.TryParse(Path.GetFileNameWithoutExtension(file), out var sequence) || sequence <= 0)
            throw new InvalidDataException("Invalid progress record path.");
        return sequence;
    }

    private async Task WriteFileAsync<T>(string path, T value, bool overwrite)
    {
        var content = JsonSerializer.SerializeToUtf8Bytes(value, Json);
        var envelope = new StoredBattle(Convert.ToHexString(SHA256.HashData(content)), content);
        var temporary = path + $".{Guid.NewGuid():N}.tmp";
        await WriteAtomicallyAsync(path, temporary, stream => JsonSerializer.SerializeAsync(stream, envelope, Json), overwrite)
            .ConfigureAwait(false);
    }

    internal async Task WriteAtomicallyAsync(string path, string temporary, Func<FileStream, Task> write, bool overwrite)
    {
        // A failed CreateNew does not grant ownership of the temporary path.
        var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None,
            bufferSize: 4096, useAsync: true);
        try
        {
            long length;
            await using (stream)
            {
                await write(stream).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
                length = stream.Length;
            }
            File.Move(temporary, path, overwrite);
            Interlocked.Add(ref bytesWritten, length);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                // Preserve the write failure even if the temporary file cannot be removed.
            }
            throw;
        }
    }

    private string ProgressDirectory(int id) => Path.Combine(directory, $"{id}.progress");
    private sealed record ProgressRecord(int Version, int BattleId, long Epoch, long Sequence, BattleProgress Progress);

    private string PathFor(int id) => Path.Combine(directory, $"{id}.json");

    // Store the exact snapshot JSON as base64 so the checksum is independent of parsing and reformatting.
    internal static JsonSerializerOptions Json => GameState.Json;
    private sealed record StoredBattle(string Sha256, byte[] Content);

    public void Dispose() => lease.Dispose();
}
