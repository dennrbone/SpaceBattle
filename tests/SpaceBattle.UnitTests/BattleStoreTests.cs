using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class BattleStoreTests
{
    [Fact]
    public async Task FailedWritePreservesValidSnapshotAndValidWriteAtomicallyReplacesIt()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-journal-{Guid.NewGuid():N}");
        try
        {
            using var store = new BattleStore(path, 0);
            var battle = new Battle(10, 10);
            var initial = GameState.Create(1, 1, 2, battle, 2);
            var journal = BattleJournal.Empty(1) with { Ownership = LocalOwnership.Owned, Snapshot = initial };
            await store.WriteAsync(journal);
            var saved = Path.Combine(path, "1.json");
            var bytes = await File.ReadAllBytesAsync(saved);
            var invalid = initial with { Battle = initial.Battle with { Config = initial.Battle.Config with { ShipSpeed = double.NaN } } };
            await Assert.ThrowsAsync<ArgumentException>(() => store.WriteAsync(journal with { Snapshot = invalid }));
            Assert.Equal(bytes, await File.ReadAllBytesAsync(saved));
            store.Read(1).Snapshot!.Validate();

            battle.AdvanceStep();
            await store.WriteAsync(journal with { Snapshot = GameState.Create(1, 1, 2, battle, 2) });
            var restored = store.Read(1);
            restored.Validate(1, 0);
            Assert.Equal(1, restored.Snapshot!.Battle.Step);
            Assert.Empty(Directory.GetFiles(path, "*.tmp"));

            var validJsonWrongChecksum = """{"sha256":"wrong","content":"e30="}""";
            await File.WriteAllTextAsync(saved, validJsonWrongChecksum);
            Assert.Throws<InvalidDataException>(() => store.Read(1));
            Assert.Equal(validJsonWrongChecksum, await File.ReadAllTextAsync(saved));
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task AtomicWritePreservesAnExistingTemporaryFileAndTheOriginalWriteError()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-journal-{Guid.NewGuid():N}");
        try
        {
            using var store = new BattleStore(path, 0);
            var destination = Path.Combine(path, "1.json");
            var temporary = Path.Combine(path, "1.json.tmp");
            await File.WriteAllTextAsync(destination, "previous checkpoint");
            await File.WriteAllTextAsync(temporary, "another writer's file");
            await Assert.ThrowsAsync<IOException>(() => store.WriteAtomicallyAsync(destination, temporary,
                _ => throw new InvalidOperationException("The existing temporary file must never be opened for writing."),
                overwrite: true));
            Assert.Equal("another writer's file", await File.ReadAllTextAsync(temporary));
            File.Delete(temporary);

            var writeFailure = new IOException("Write interrupted.");
            var moved = temporary + ".moved";
            var error = await Assert.ThrowsAsync<IOException>(() => store.WriteAtomicallyAsync(destination, temporary,
                async stream =>
                {
                    await stream.WriteAsync("partial checkpoint"u8.ToArray());
                    await stream.DisposeAsync();
                    File.Move(temporary, moved);
                    Directory.CreateDirectory(temporary);
                    throw writeFailure;
                }, overwrite: true));
            Assert.Same(writeFailure, error);
            Assert.Equal("previous checkpoint", await File.ReadAllTextAsync(destination));
            Assert.True(Directory.Exists(temporary));
            Assert.Equal(0, store.BytesWritten);
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void DirectoryCannotBeReopenedAsAnotherNode()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-journal-{Guid.NewGuid():N}");
        try
        {
            using (new BattleStore(path, 0))
            {
            }
            Assert.Throws<InvalidOperationException>(() => new BattleStore(path, 1));
            using var original = new BattleStore(path, 0);
            File.WriteAllText(Path.Combine(path, "unrelated.json"), "{}");
            File.WriteAllText(Path.Combine(path, "-1.json"), "{}");
            Assert.Empty(original.BattleIds());
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }
    [Fact]
    public async Task ReplaysOnlyContiguousRecordsFromTheCurrentEpochAndSkipsCoveredRecords()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-progress-{Guid.NewGuid():N}");
        try
        {
            using var store = new BattleStore(path, 0);
            var battle = new Battle(10, 10);
            var state = GameState.Create(1, 1, 2, battle, 2);
            var journal = BattleJournal.Empty(1) with { Ownership = LocalOwnership.Owned, Snapshot = state };
            await store.WriteAsync(journal);
            var request = new BattleSnapshotRequest(1, 1, 2, battle.GetSnapshot());
            var opening = new BattleProgress(null, state.Battle.Events.Length, 0, 10, [], request, null, 0, null, 0, 0, null);
            await store.AppendAsync(1, 0, 1, opening);
            var address = Path.Combine(path, "1.progress");
            var opened = store.Read(1);
            Assert.Equal(1, opened.ProgressSequence);
            Assert.Equal(0, opened.Snapshot!.OpenRequest!.Snapshot.Step);

            var packet = PacketState.From(1, 0, Guid.NewGuid(), [BattleOrder.Move(1, 10)]);
            var admission = opening with { OpenedRequest = null, AcceptedPacket = packet, RepliedPlayers = [1], IncomingCount = 1 };
            await store.AppendAsync(1, 0, 3, admission);
            Assert.Throws<InvalidDataException>(() => store.Read(1));
            File.Delete(Path.Combine(address, "3.json"));
            await store.AppendAsync(1, 1, 2, admission);
            Assert.Throws<InvalidDataException>(() => store.Read(1));
            File.Delete(Path.Combine(address, "2.json"));
            await store.AppendAsync(1, 0, 2, admission);
            await Assert.ThrowsAsync<IOException>(() => store.AppendAsync(1, 0, 2, admission));
            var recovered = store.Read(1);
            recovered.Snapshot!.Validate();
            Assert.Equal(packet.MessageId, Assert.Single(recovered.Snapshot.Incoming).MessageId);
            Assert.Equal(2, recovered.ProgressSequence);

            // Crash between checkpoint replacement and pruning. Old entries can remain on disk.
            await store.WriteAsync(recovered);
            await File.WriteAllTextAsync(Path.Combine(address, "1.json"), "old entry");
            Assert.Equal(packet.MessageId, Assert.Single(store.Read(1).Snapshot!.Accepted).MessageId);
            store.Prune(1, 2);
            Assert.Empty(Directory.GetFiles(address));
            Assert.Equal(2, store.Read(1).ProgressSequence);
            await File.WriteAllTextAsync(Path.Combine(address, "3.json"), """{"sha256":"wrong","content":"e30="}""");
            Assert.Throws<InvalidDataException>(() => store.Read(1));
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task InvalidRecordNamesAndProgressOnNonOwnersFailClosed()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-progress-{Guid.NewGuid():N}");
        try
        {
            using var store = new BattleStore(path, 0);
            var baseline = BattleJournal.Empty(1);
            await store.WriteAsync(baseline);
            var address = Path.Combine(path, "1.progress");
            Directory.CreateDirectory(address);
            foreach (var name in new[] { "0", "overflow-9", "9223372036854775808" })
            {
                var file = Path.Combine(address, name + ".json");
                await File.WriteAllTextAsync(file, "{}");
                Assert.Throws<InvalidDataException>(() => store.Read(1));
                File.Delete(file);
            }
            var record = new BattleProgress(null, 0, null, 0, [], null, null, 0, null, 0, 0, null);
            await store.AppendAsync(1, 0, 1, record);
            Assert.Throws<InvalidDataException>(() => store.Read(1));
            File.Delete(Path.Combine(address, "1.json"));

            var journalPath = Path.Combine(path, "1.json");
            await File.WriteAllTextAsync(journalPath, "null");
            Assert.Throws<InvalidDataException>(() => store.Read(1));
            await File.WriteAllTextAsync(journalPath, """{"sha256":"wrong","content":null}""");
            Assert.Throws<InvalidDataException>(() => store.Read(1));
            var content = "null"u8.ToArray();
            await File.WriteAllTextAsync(journalPath, System.Text.Json.JsonSerializer.Serialize(new
            {
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(content)),
                Content = content
            }, BattleStore.Json));
            Assert.Throws<InvalidDataException>(() => store.Read(1));
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public async Task LegacyCheckpointWithoutAProgressCursorCanStartANewJournal()
    {
        var path = Path.Combine(Path.GetTempPath(), $"spacebattle-legacy-{Guid.NewGuid():N}");
        try
        {
            using var store = new BattleStore(path, 0);
            var battle = new Battle(10, 10);
            var state = GameState.Create(1, 1, 2, battle, 2);
            var original = BattleJournal.Empty(1) with { Ownership = LocalOwnership.Owned, Snapshot = state };
            var json = System.Text.Json.JsonSerializer.SerializeToNode(original, BattleStore.Json)!.AsObject();
            Assert.True(json.Remove("progressSequence"));
            var oldFormat = System.Text.Json.JsonSerializer.SerializeToUtf8Bytes(json, BattleStore.Json);
            var file = System.Text.Json.JsonSerializer.Serialize(new
            {
                Sha256 = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(oldFormat)), Content = oldFormat
            }, BattleStore.Json);
            await File.WriteAllTextAsync(Path.Combine(path, "1.json"), file);
            var restored = store.Read(1);
            Assert.Equal(0, restored.ProgressSequence);
            restored.Validate(1, 0);
            restored.Snapshot!.Validate();
            var opening = new BattleProgress(null, state.Battle.Events.Length, 0, 10, [],
                new BattleSnapshotRequest(1, 1, 2, battle.GetSnapshot()), null, 0, null, 0, 0, null);
            await store.AppendAsync(1, 0, 1, opening);
            var progressed = store.Read(1);
            Assert.Equal(1, progressed.ProgressSequence);
            Assert.Equal(0, progressed.Snapshot!.OpenRequest!.Snapshot.Step);
        }
        finally
        {
            if (Directory.Exists(path))
                Directory.Delete(path, recursive: true);
        }
    }

    [Fact]
    public void OwnershipJournalRejectsConflictingAndIncompleteTransferRecords()
    {
        var state = GameState.Create(1, 1, 2, new Battle(10, 10), 2);
        var vacant = BattleJournal.Empty(1);
        var inTicket = new TransferTicket(Guid.NewGuid(), 1, 1, 0, 1);
        var outTicket = new TransferTicket(Guid.NewGuid(), 1, 0, 1, 1);
        var owned = vacant with { Ownership = LocalOwnership.Owned, Snapshot = state };
        var staged = vacant.Change(inTicket, TransferPhase.Staged) with { Staged = new(inTicket, state) };
        var preparing = owned.Change(outTicket, TransferPhase.Preparing) with
        {
            Ownership = LocalOwnership.Preparing, CurrentTransfer = outTicket.TransferId
        };
        var released = preparing.Change(outTicket, TransferPhase.Released) with
        {
            Ownership = LocalOwnership.Released, Epoch = outTicket.Epoch
        };
        var forwarded = released.Change(outTicket, TransferPhase.Committed) with { Ownership = LocalOwnership.Forwarded };
        foreach (var journal in new[] { vacant, owned, staged, preparing, released, forwarded })
            journal.Validate(1, 0);
        Reject(owned with { Version = 9 }, owned with { BattleId = 2 }, owned with { Epoch = -1 },
            owned with { ProgressSequence = -1 }, owned with { Ownership = (LocalOwnership)20 },
            owned with { Transfers = null! }, owned with { Snapshot = null }, vacant with { Snapshot = state },
            owned with { Snapshot = state with { BattleId = 2 } }, owned with { CurrentTransfer = outTicket.TransferId },
            staged with { Transfers = [null!] }, staged with { Transfers = [new(null!, TransferPhase.Staged)] },
            staged with { Transfers = [.. staged.Transfers, .. staged.Transfers] },
            staged with { Staged = new(null!, state) }, staged with { Staged = new(inTicket, null!) },
            staged with { Staged = new(inTicket, state with { BattleId = 2 }) },
            staged with { Staged = new(inTicket with { Target = 1 }, state) },
            staged with { Epoch = inTicket.Epoch }, staged with { Transfers = [] },
            staged with { Staged = new(inTicket with { Source = 2 }, state) },
            staged with { Ownership = LocalOwnership.Owned, Snapshot = state },
            preparing with { CurrentTransfer = null }, preparing.Change(outTicket, TransferPhase.Committed),
            released with { Epoch = 2 }, released.Change(outTicket with { Source = 2, Target = 0 }, TransferPhase.Released));

        foreach (var ticket in new[] { inTicket with { BattleId = 2 }, inTicket with { TransferId = Guid.Empty },
            inTicket with { Epoch = 0 }, inTicket with { Source = 0 }, inTicket with { Target = 2 } })
            Reject(vacant.Change(ticket, TransferPhase.Staged));
        Reject(vacant.Change(inTicket, (TransferPhase)100));

        static void Reject(params BattleJournal[] records)
        {
            foreach (var journal in records)
                Assert.Throws<InvalidDataException>(() => journal.Validate(1, 0));
        }
    }
}
