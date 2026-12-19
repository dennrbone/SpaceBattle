using System.Net.WebSockets;
using System.Text.Json;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class BattleCrashRecoveryTests
{
    private const int BattleId = 9;
    private static readonly AgentOrder FirstOrder = new(10, BattleOrderKind.RotateClockwise);
    private static readonly AgentOrder SecondOrder = new(20, BattleOrderKind.RotateCounterClockwise);

    [Fact]
    public async Task CrashAfterAdmissionBeforeExecutionPreservesThePacketAndItsReceipt()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var node = cluster.A;
        await node.CreateAsync(BattleId);
        await node.WaitForStepAsync(BattleId, 10);
        var id = Guid.NewGuid();
        using (var a = await node.ConnectAsync(BattleId, "alice"))
        {
            Assert.Equal(0, await a.SnapshotAsync());
            Assert.Equal("accepted", await a.ReplyAsync(0, id, FirstOrder));
            await node.CrashAsync();
        }
        var state = Inspect(node).Snapshot!;
        Assert.Empty(Changes(state));
        Assert.Equal(id, Assert.Single(state.Incoming.Concat(state.Mailbox)).MessageId);

        await node.StartAsync();
        using var recovered = await node.ConnectAsync(BattleId, "alice");
        using var b = await node.ConnectAsync(BattleId, "bob");
        Assert.Equal(0, await recovered.SnapshotAsync());
        Assert.Equal(0, await b.SnapshotAsync());
        Assert.Equal("accepted", await recovered.ReplyAsync(0, id, FirstOrder));
        var second = Guid.NewGuid();
        Assert.Equal("accepted", await b.ReplyAsync(0, second, SecondOrder));
        Assert.Equal(10, await recovered.SnapshotAsync());
        var checkpoint = await node.CheckpointAsync(BattleId);
        Assert.Equal(new[] { id, second }, checkpoint.Accepted.Select(packet => packet.MessageId));
        Assert.Equal(new int?[] { 1, 2 }, Changes(checkpoint).Select(entry => entry.PlayerId));
    }

    [Fact]
    public async Task CrashAfterExecutionBeforeCommitReplaysOnlyTheUnpublishedResult()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var node = cluster.A;
        await node.CreateAsync(BattleId);
        await node.WaitForStepAsync(BattleId, 10);
        using var a = await node.ConnectAsync(BattleId, "alice");
        using var b = await node.ConnectAsync(BattleId, "bob");
        Assert.Equal(0, await a.SnapshotAsync());
        Assert.Equal(0, await b.SnapshotAsync());

        // Record 1 publishes the opening. Records 2 and 3 admit the packets.
        // The atomic rename for the next publication fails after both commands have run.
        var blocked = Path.Combine(node.Directory, $"{BattleId}.progress", "4.json");
        Directory.CreateDirectory(blocked);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Assert.Equal("accepted", await a.ReplyAsync(0, first, FirstOrder));
        Assert.Equal("accepted", await b.ReplyAsync(0, second, SecondOrder));
        var waitingForPublication = a.SnapshotAsync();
        await node.WaitForLogAsync($"Unable to persist progress 4 for battle {BattleId}.");
        Assert.False(waitingForPublication.IsCompleted);
        await node.CrashAsync();
        await Assert.ThrowsAsync<WebSocketException>(() => waitingForPublication);
        Directory.Delete(blocked);

        var stored = Inspect(node);
        Assert.Equal(3, stored.ProgressSequence);
        Assert.Equal(new[] { first, second }, stored.Snapshot!.Mailbox.Concat(stored.Snapshot.Incoming)
            .Select(packet => packet.MessageId));
        Assert.Empty(Changes(stored.Snapshot));

        await node.StartAsync();
        using var recovered = await node.ConnectAsync(BattleId, "alice");
        var step = await recovered.SnapshotAsync();
        if (step == 0)
            step = await recovered.SnapshotAsync();
        Assert.Equal(10, step);
        Assert.Equal("accepted", await recovered.ReplyAsync(0, first, FirstOrder));
        var state = await node.CheckpointAsync(BattleId);
        Assert.Equal(new[] { first, second }, state.Accepted.Select(packet => packet.MessageId));
        Assert.Equal(new int?[] { 1, 2 }, Changes(state).Select(entry => entry.PlayerId));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CommittedResultSurvivesCrashOnEitherSideOfPublication(bool sent)
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var node = cluster.A;
        var marker = Path.Combine(node.Directory, "before-websocket");
        if (!sent)
        {
            await node.CrashAsync();
            await node.StartAsync(publicationMarker: marker);
        }
        await node.CreateAsync(BattleId);
        await node.WaitForStepAsync(BattleId, 10);
        using var a = await node.ConnectAsync(BattleId, "alice");
        using var b = await node.ConnectAsync(BattleId, "bob");
        Assert.Equal(0, await a.SnapshotAsync());
        Assert.Equal(0, await b.SnapshotAsync());
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        Assert.Equal("accepted", await a.ReplyAsync(0, first, FirstOrder));
        Assert.Equal("accepted", await b.ReplyAsync(0, second, SecondOrder));
        var outgoing = a.NextAsync("battleSnapshot");

        BattleSnapshot published;
        if (sent)
        {
            published = (await outgoing).GetProperty("snapshot").Deserialize<BattleSnapshot>(GameState.Json)!;
            await node.CrashAsync();
        }
        else
        {
            while (!File.Exists(marker))
                await Task.Delay(10, cluster.Token);
            published = JsonSerializer.Deserialize<BattleSnapshot>(await File.ReadAllTextAsync(marker, cluster.Token), GameState.Json)!;
            Assert.False(outgoing.IsCompleted);
            await node.CrashAsync();
            await Assert.ThrowsAsync<WebSocketException>(() => outgoing);
        }

        Assert.Equal(10, published.Step);
        var stored = Inspect(node);
        Assert.Equal(4, stored.ProgressSequence);
        var saved = stored.Snapshot!;
        Assert.Empty(saved.Mailbox);
        Assert.Empty(saved.Incoming);
        Assert.Equal(new int?[] { 1, 2 }, Changes(saved).Select(entry => entry.PlayerId));
        Assert.Equal(Json(published), Json(saved.OpenRequest!.Snapshot));

        await node.StartAsync();
        using var recoveredAlice = await node.ConnectAsync(BattleId, "alice");
        using var recoveredBob = await node.ConnectAsync(BattleId, "bob");
        var restored = (await recoveredAlice.NextAsync("battleSnapshot")).GetProperty("snapshot")
            .Deserialize<BattleSnapshot>(GameState.Json)!;
        Assert.Equal(Json(published), Json(restored));
        Assert.Equal("accepted", await recoveredAlice.ReplyAsync(0, first, FirstOrder));
        Assert.Equal("accepted", await recoveredBob.ReplyAsync(0, second, SecondOrder));
        Assert.Equal("messageIdConflict", await recoveredBob.ReplyAsync(0, second, FirstOrder));
        var checkpoint = await node.CheckpointAsync(BattleId);
        Assert.Equal(saved.Battle.Events, checkpoint.Battle.Events);
        Assert.Equal(new[] { first, second }, checkpoint.Accepted.Select(packet => packet.MessageId));
    }

    private static BattleJournal Inspect(MigrationCluster.Node node)
    {
        using var store = new BattleStore(node.Directory, node.Id);
        return store.Read(BattleId);
    }

    private static BattleEvent[] Changes(GameState state) => state.Battle.Events
        .Where(entry => entry.Kind == BattleEventKind.ShipDirectionChanged).ToArray();

    private static string Json<T>(T value) => JsonSerializer.Serialize(value, GameState.Json);
}
