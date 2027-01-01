using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class ServerDescriptionTests : IDisposable
{
    private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory();
    private string FileName => Path.Combine(directory.FullName, "server.json");
    private string Journal => Path.Combine(directory.FullName, "1.json");
    private static readonly ServerDescription Defaults = new(1, 0, 4, 2, 60000, GameState.CurrentVersion);

    public void Dispose() => directory.Delete(recursive: true);

    private WebApplication Build(params string[] args) => Program.Build([
        $"--BattleServer:DataDirectory={directory.FullName}", "--BattleServer:NodeId=0",
        "--BattleServer:Port=0", "--BattleServer:ManagementToken=private-management-token-123456789",
        "--BattleServer:AlicePassword=alice-secret", "--BattleServer:BobPassword=bob-secret",
        "--BattleServer:CertificatePassword=certificate-secret", "--BattleServer:CertificatePath=",
        "--BattleServer:Peers:1:Address=http://localhost:8000",
        "--BattleServer:Peers:1:Token=private-peer-token-123456789012345", .. args
    ]);

    [Fact]
    public async Task PersistsOnlyEffectiveSettingsAndUpdatesThemUnderLease()
    {
        await using (var app = Build())
        {
            var json = File.ReadAllText(FileName);
            Assert.Equal(JsonSerializer.Serialize(Defaults, GameState.Json), json);
            Assert.Equal(Defaults, JsonSerializer.Deserialize<ServerDescription>(json, GameState.Json));
            Assert.Equal(4, app.Services.GetRequiredService<BattleScheduler>().GetWorkerLoads().Count);
            Assert.Throws<IOException>(() => new BattleStore(directory.FullName, 0, Defaults with { Workers = 3 }));
            Assert.Equal(json, File.ReadAllText(FileName));
        }
        foreach (var timeout in new[] { -1, 1234 })
        {
            await using var app = Build("--BattleServer:Workers=3", "--BattleServer:IncomingCapacity=5",
                $"--BattleServer:ReplyTimeoutMs={timeout}");
            Assert.Equal(3, app.Services.GetRequiredService<BattleScheduler>().GetWorkerLoads().Count);
            Assert.Equal(Defaults with { Workers = 3, IncomingCapacity = 5, ReplyTimeoutMs = timeout },
                JsonSerializer.Deserialize<ServerDescription>(File.ReadAllText(FileName), GameState.Json));
            Assert.Empty(directory.GetFiles("*.tmp"));
        }
    }

    [Fact]
    public async Task LegacyDirectoryRestoresSnapshotBeforeAcceptingNewWork()
    {
        var state = GameState.Create(1, 1, 2, new Battle(10, 10), 7) with
        {
            Player1Login = "alice", Player2Login = "bob"
        };
        using (var store = new BattleStore(directory.FullName, 0))
            await store.WriteAsync(BattleJournal.Empty(1) with { Ownership = LocalOwnership.Owned, Snapshot = state });
        Assert.False(File.Exists(FileName));
        var original = File.ReadAllBytes(Journal);
        await using (var app = Build())
        {
            Assert.True(app.Services.GetRequiredService<BattleScheduler>().Receiver.IsParticipant(1, 1));
            Assert.Equal(original, File.ReadAllBytes(Journal));
        }
        using var reopened = new BattleStore(directory.FullName, 0, Defaults);
        Assert.Equal([1], reopened.BattleIds());
        Assert.Equal(7, reopened.Read(1).Snapshot!.PacketCapacity);
    }

    [Fact]
    public void RejectsMalformedForeignOrUnsupportedDescriptionsBeforeOpeningBattles()
    {
        File.WriteAllText(Journal, "preserve this checkpoint");
        var json = JsonSerializer.Serialize(Defaults, GameState.Json);
        var invalid = new[]
        {
            Defaults with { Version = 2 }, Defaults with { SnapshotVersion = 2 }, Defaults with { NodeId = 1 },
            Defaults with { Workers = 0 }, Defaults with { IncomingCapacity = -1 },
            Defaults with { ReplyTimeoutMs = 0 }, Defaults with { ReplyTimeoutMs = -2 }
        };
        foreach (var data in invalid.Select(value => JsonSerializer.Serialize(value, GameState.Json))
            .Concat(["{", "null", "{}", json.Insert(1, "\"private-value\":1,"), json.Insert(1, "\"nodeId\":0,")]))
        {
            File.WriteAllText(FileName, data);
            var error = Assert.Throws<InvalidDataException>(() => Build());
            Assert.DoesNotContain("private-value", error.ToString());
            Assert.Equal(data, File.ReadAllText(FileName));
            Assert.Equal("preserve this checkpoint", File.ReadAllText(Journal));
        }
        foreach (var node in new[] { -1, MigrationOptions.MaxNodeId + 1 })
            Assert.Throws<InvalidDataException>(() => (Defaults with { NodeId = node }).Validate(node));
        // A failed startup must not leak the lease.
        File.WriteAllText(FileName, json);
        using var restored = new BattleStore(directory.FullName, 0, Defaults);
    }

    [Fact]
    public void RecoveryRejectsOrphanedAndIncompatibleTransferMetadata()
    {
        var ticket = new TransferTicket(Guid.NewGuid(), 1, 0, 1, 1);
        var state = GameState.Create(1, 1, 2, new Battle(10, 10), 2);
        var reservation = BattleJournal.Empty(1).Change(ticket, TransferPhase.Staged);
        Assert.Throws<InvalidDataException>(() => reservation.Validate(1, 1));
        var wrongSource = reservation with { Staged = new(ticket, state, Defaults with { NodeId = 1 }) };
        Assert.Throws<InvalidDataException>(() => wrongSource.Validate(1, 1));
        var released = BattleJournal.Empty(1).Change(ticket, TransferPhase.Released,
            sourceDescription: Defaults with { SnapshotVersion = 2 }) with
        {
            Ownership = LocalOwnership.Released, Epoch = 1, Snapshot = state, CurrentTransfer = ticket.TransferId
        };
        Assert.Throws<InvalidDataException>(() => released.Validate(1, 0));
    }

    [Fact]
    public void ReadAndAtomicWriteFailuresLeaveFilesAndJournalIntact()
    {
        File.WriteAllText(Journal, "unchanged");
        Directory.CreateDirectory(FileName);
        var sentinel = Path.Combine(FileName, "unreadable");
        File.WriteAllText(sentinel, "private-value");
        Assert.Equal("Unable to read server.json.", Assert.Throws<IOException>(() => Build()).Message);
        Assert.Equal("private-value", File.ReadAllText(sentinel));
        Directory.Delete(FileName, recursive: true);

        if (OperatingSystem.IsWindows())
        {
            File.WriteAllText(FileName, JsonSerializer.Serialize(Defaults, GameState.Json));
            using var locked = File.Open(FileName, FileMode.Open, FileAccess.Read, FileShare.Read);
            AssertWriteFailure();
            Assert.Equal(Defaults, JsonSerializer.Deserialize<ServerDescription>(File.ReadAllText(FileName), GameState.Json));
        }
        else
        {
            // A dangling link looks missing on read, but CreateNew semantics must preserve it.
            var missing = Path.Combine(directory.FullName, "missing");
            File.CreateSymbolicLink(FileName, missing);
            AssertWriteFailure();
            Assert.Equal(missing, new FileInfo(FileName).LinkTarget);
            Assert.False(File.Exists(missing));
        }
        Assert.Equal("unchanged", File.ReadAllText(Journal));
        Assert.Empty(directory.GetFiles("*.tmp"));

        void AssertWriteFailure() => Assert.Equal("Unable to write server.json.",
            Assert.Throws<IOException>(() => Build("--BattleServer:Workers=1")).Message);
    }
}
