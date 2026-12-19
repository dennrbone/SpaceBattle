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
            Assert.Empty(original.BattleIds());
        }
        finally
        {
            Directory.Delete(path, recursive: true);
        }
    }
}
