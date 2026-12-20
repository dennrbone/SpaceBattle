using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Http;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class BattleMigrationIntegrationTests
{
    private static readonly AgentOrder AliceTurn = new(10, BattleOrderKind.RotateClockwise);
    private static readonly AgentOrder BobTurn = new(20, BattleOrderKind.RotateCounterClockwise);

    [Fact]
    public async Task GameAt110RetainsSnapshot100ReceiptsRulesAndOwnershipAcrossProcesses()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var (source, target) = (cluster.A, cluster.B);
        const int id = 1;
        await source.CreateAsync(id);
        using var a = await source.ConnectAsync(id, "alice");
        using var b = await source.ConnectAsync(id, "bob");
        for (var step = 0; step < 100; step += 10)
        {
            Assert.Equal(step, await a.SnapshotAsync());
            Assert.Equal(step, await b.SnapshotAsync());
            Assert.Equal(step + 10, (await source.WaitForStepAsync(id, step + 10)).Battle.Step);
            Assert.Equal("accepted", await a.ReplyAsync(step, Guid.NewGuid()));
            Assert.Equal("accepted", await b.ReplyAsync(step, Guid.NewGuid()));
        }

        Assert.Equal(100, await a.SnapshotAsync());
        Assert.Equal(100, await b.SnapshotAsync());
        var first = Guid.NewGuid();
        Assert.Equal("accepted", await a.ReplyAsync(100, first, AliceTurn));
        var waiting = await source.WaitForStepAsync(id, 110);
        Assert.Equal(100, waiting.OpenRequest!.Snapshot.Step);
        Assert.Equal(BattleScheduler.DefaultReplyTimeout, waiting.ReplyTimeout);
        Assert.InRange(waiting.WaitRemaining!.Value, TimeSpan.Zero, BattleScheduler.DefaultReplyTimeout);

        var transferId = Guid.NewGuid();
        Assert.Equal("Committed", Phase(await source.MoveAsync(id, target, transferId)));
        var moved = await a.NextAsync("battleMoved");
        Assert.Equal(new UriBuilder(target.Origin) { Scheme = "ws", Path = "/ws/battles/1" }.Uri,
            new Uri(moved.GetProperty("reconnect").GetString()!));
        Assert.Equal("Committed", Phase(await source.MoveAsync(id, target, transferId)));
        using (var removed = await source.ControlAsync(id, "/save"))
            Assert.Equal(HttpStatusCode.Conflict, removed.StatusCode);

        using var retry = await target.ConnectAsync(id, "alice");
        using var second = await target.ConnectAsync(id, "bob");
        Assert.Equal(100, await retry.SnapshotAsync());
        Assert.Equal(100, await second.SnapshotAsync());
        Assert.Equal("accepted", await retry.ReplyAsync(100, first, AliceTurn));
        Assert.Equal("messageIdConflict", await retry.ReplyAsync(100, first));
        var stillWaiting = await target.CheckpointAsync(id);
        Assert.Equal(110, stillWaiting.Battle.Step);
        Assert.Equal(waiting.OpenRequest.Snapshot.Step, stillWaiting.OpenRequest!.Snapshot.Step);
        Assert.Equal("accepted", await second.ReplyAsync(100, Guid.NewGuid(), BobTurn));
        Assert.Equal(110, await retry.SnapshotAsync());
        Assert.Equal(110, await second.SnapshotAsync());
        var resumed = await target.WaitForStepAsync(id, 120);
        Assert.Equal(2, resumed.Battle.Events.Count(evt => evt.Kind == BattleEventKind.ShipDirectionChanged));

        await target.CrashAsync();
        await target.StartAsync();
        using var recovered = await target.ConnectAsync(id, "alice");
        Assert.Equal("accepted", await recovered.ReplyAsync(100, first, AliceTurn));
        var afterRestart = await target.CheckpointAsync(id);
        Assert.Equal(2, afterRestart.Battle.Events.Count(evt => evt.Kind == BattleEventKind.ShipDirectionChanged));
    }

    [Fact]
    public async Task OppositeTransfersBufferInOrderWhileAnUnrelatedBattleContinues()
    {
        await using var cluster = await MigrationCluster.StartAsync(capacity: 1);
        var (left, right) = (cluster.A, cluster.B);
        const int outbound = 2;
        const int other = 3;
        const int inbound = MigrationCluster.Node1FirstBattle;
        await Task.WhenAll(left.CreateAsync(outbound), left.CreateAsync(other), right.CreateAsync(inbound));
        using var a = await left.ConnectAsync(outbound, "alice");
        using var b = await left.ConnectAsync(outbound, "bob");
        using var independentA = await left.ConnectAsync(other, "alice");
        using var independentB = await left.ConnectAsync(other, "bob");
        using var inboundA = await right.ConnectAsync(inbound, "alice");
        using var inboundB = await right.ConnectAsync(inbound, "bob");
        Assert.Equal(0, await a.SnapshotAsync());
        Assert.Equal(0, await b.SnapshotAsync());
        Assert.Equal(0, await independentA.SnapshotAsync());
        Assert.Equal(0, await independentB.SnapshotAsync());
        Assert.Equal(0, await inboundA.SnapshotAsync());
        Assert.Equal(0, await inboundB.SnapshotAsync());
        await left.WaitForStepAsync(outbound, 10);

        var stage = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.InterceptTarget(right, async call =>
        {
            if (call.Operation != "stage" || call.BattleId != outbound)
                return false;
            using var response = await call.ForwardAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            stage.TrySetResult();
            await release.Task.WaitAsync(cluster.Token);
            await call.RespondAsync(response);
            return true;
        });

        var outboundTransfer = left.MoveAsync(outbound, right, Guid.NewGuid());
        await stage.Task.WaitAsync(cluster.Token);
        var inboundTransfer = right.MoveAsync(inbound, left, Guid.NewGuid());
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        try
        {
            using var staged = await right.ControlAsync(outbound, "/save");
            Assert.Equal(HttpStatusCode.Conflict, staged.StatusCode);
            Assert.Equal("accepted", await a.ReplyAsync(0, first, AliceTurn));
            Assert.Equal("retryLater", await b.ReplyAsync(0, second, BobTurn));
            Assert.Equal("accepted", await independentA.ReplyAsync(0, Guid.NewGuid(), AliceTurn));
            await ReplyWithRetry(independentB, 0, Guid.NewGuid(), BobTurn);
            Assert.True(await independentA.SnapshotAsync() > 0);
            Assert.Equal("Committed", Phase(await inboundTransfer));
        }
        finally
        {
            release.TrySetResult();
        }
        Assert.Equal("Committed", Phase(await outboundTransfer));

        Assert.Equal("battleMoved", (await inboundA.NextAsync("battleMoved")).GetProperty("type").GetString());
        using var movedIn = await left.ConnectAsync(inbound, "bob");
        Assert.Equal(0, await movedIn.SnapshotAsync());

        using var movedA = await right.ConnectAsync(outbound, "alice");
        using var movedB = await right.ConnectAsync(outbound, "bob");
        Assert.Equal(0, await movedA.SnapshotAsync());
        Assert.Equal("accepted", await movedA.ReplyAsync(0, first, AliceTurn));
        await ReplyWithRetry(movedB, 0, second, BobTurn);
        Assert.Equal(10, await movedA.SnapshotAsync());
        var saved = await right.CheckpointAsync(outbound);
        Assert.Equal(new[] { first, second }, saved.Accepted.Select(packet => packet.MessageId));
        Assert.Equal(new[] { 1, 2 }, saved.Battle.Events.Where(evt => evt.Kind == BattleEventKind.ShipDirectionChanged)
            .Select(evt => evt.PlayerId!.Value));
    }

    [Fact]
    public async Task LostCommitResponseKeepsSourceFencedAcrossRestartsAndRetry()
    {
        await using var cluster = await MigrationCluster.StartAsync(sourceDemo: true);
        var (source, target) = (cluster.A, cluster.B);
        const int id = 1;
        using var alice = await source.ConnectAsync(id, "alice");
        Assert.Equal(0, await alice.SnapshotAsync());
        var packet = Guid.NewGuid();
        Assert.Equal("accepted", await alice.ReplyAsync(0, packet, AliceTurn));
        await source.WaitForStepAsync(id, 10);
        var dropped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.InterceptTarget(target, async call =>
        {
            if (call.BattleId != id)
                return false;
            if (call.Operation == "commit" && !dropped.Task.IsCompleted)
            {
                using var response = await call.ForwardAsync();
                Assert.Equal(HttpStatusCode.OK, response.StatusCode);
                dropped.TrySetResult();
                call.Context.Abort();
                return true;
            }
            if (call.Operation == "status" && dropped.Task.IsCompleted)
            {
                call.Context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
                return true;
            }
            return false;
        });
        var transfer = Guid.NewGuid();
        var moving = source.MoveAsync(id, target, transfer);
        await dropped.Task.WaitAsync(cluster.Token);
        Assert.Equal("Released", Phase(await moving));
        Assert.Equal("retryLater", await alice.ReplyAsync(0, Guid.NewGuid(), AliceTurn));

        await Task.WhenAll(source.CrashAsync(), target.CrashAsync());
        await Task.WhenAll(source.StartAsync(demo: true), target.StartAsync());
        Assert.Equal("Released", await source.StatusAsync(id, transfer));
        using (var removed = await source.ControlAsync(id, "/save"))
            Assert.Equal(HttpStatusCode.Conflict, removed.StatusCode);
        using var newAlice = await target.ConnectAsync(id, "alice");
        using var newBob = await target.ConnectAsync(id, "bob");
        Assert.Equal(0, await newBob.SnapshotAsync());
        Assert.Equal(0, await newAlice.SnapshotAsync());
        Assert.Equal("accepted", await newAlice.ReplyAsync(0, packet, AliceTurn));
        Assert.Equal("accepted", await newBob.ReplyAsync(0, Guid.NewGuid(), BobTurn));
        Assert.Equal(10, await newAlice.SnapshotAsync());
        cluster.InterceptTarget(target, _ => Task.FromResult(false));
        Assert.Equal("Committed", Phase(await source.MoveAsync(id, target, transfer)));
        Assert.Equal("Committed", await target.StatusAsync(id, transfer));

        using var oldRoute = await source.ConnectAsync(id, "bob");
        Assert.Equal(id, (await oldRoute.NextAsync("battleMoved")).GetProperty("battleId").GetInt32());

        // Move the same battle back. A prior local forwarding record cannot prevent a newer epoch.
        Assert.Equal("Committed", Phase(await target.MoveAsync(id, source, Guid.NewGuid())));
        using var returned = await source.ConnectAsync(id, "alice");
        Assert.Equal("accepted", await returned.ReplyAsync(0, packet, AliceTurn));
        var state = await source.CheckpointAsync(id);
        Assert.Equal(2, state.Battle.Events.Count(evt => evt.Kind == BattleEventKind.ShipDirectionChanged));
    }

    [Fact]
    public async Task PreFenceFaultAndSourceCrashRollBackAndCleanTargetReservation()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var (source, target) = (cluster.A, cluster.B);
        const int id = 5;
        await source.CreateAsync(id);
        var blocked = Guid.NewGuid();
        cluster.InterceptTarget(target, call =>
        {
            if (call.Operation != "stage")
                return Task.FromResult(false);
            call.Context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return Task.FromResult(true);
        });
        Assert.Equal("Aborted", Phase(await source.MoveAsync(id, target, blocked)));
        Assert.Equal("Aborted", Phase(await source.MoveAsync(id, target, blocked)));
        Assert.Equal(id, (await source.CheckpointAsync(id)).BattleId);

        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var drop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.InterceptTarget(target, async call =>
        {
            if (call.Operation != "stage")
                return false;
            using var response = await call.ForwardAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            staged.TrySetResult();
            await drop.Task.WaitAsync(cluster.Token);
            call.Context.Abort();
            return true;
        });
        var transfer = Guid.NewGuid();
        var inFlight = source.MoveAsync(id, target, transfer);
        await staged.Task.WaitAsync(cluster.Token);
        await target.CrashAsync();
        await target.StartAsync();
        Assert.Equal("Staged", await target.StatusAsync(id, transfer));
        using (var inactive = await target.ControlAsync(id, "/save"))
            Assert.Equal(HttpStatusCode.Conflict, inactive.StatusCode);
        using var a = await source.ConnectAsync(id, "alice");
        Assert.Equal(0, await a.SnapshotAsync());
        var accepted = Guid.NewGuid();
        Assert.Equal("accepted", await a.ReplyAsync(0, accepted, AliceTurn));
        await source.CrashAsync();
        using (var store = new BattleStore(source.Directory, source.Id))
        {
            var durable = store.Read(id);
            Assert.Equal(LocalOwnership.Preparing, durable.Ownership);
            Assert.Equal(accepted, Assert.Single(durable.Snapshot!.Incoming).MessageId);
            Assert.DoesNotContain(durable.Snapshot.Battle.Events, pair => pair.Kind == BattleEventKind.ShipDirectionChanged);
        }
        drop.TrySetResult();
        await Assert.ThrowsAsync<HttpRequestException>(() => inFlight);
        await source.StartAsync();
        Assert.Equal("Aborted", await source.StatusAsync(id, transfer));
        using var recovered = await source.ConnectAsync(id, "alice");
        Assert.Equal("accepted", await recovered.ReplyAsync(0, accepted, AliceTurn));
        while (await target.StatusAsync(id, transfer) != "Aborted")
            await Task.Delay(20, cluster.Token);
        cluster.InterceptTarget(target, _ => Task.FromResult(false));
        Assert.Equal("Committed", Phase(await source.MoveAsync(id, target, Guid.NewGuid())));
    }

    [Fact]
    public async Task RejectsUnauthorizedAndUnknownFormatAndPreservesCorruptFile()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var (source, target) = (cluster.A, cluster.B);
        const int id = 6;
        await source.CreateAsync(id);
        var session = await source.LoginAsync("alice");
        using var unsuspected = new HttpRequestMessage(HttpMethod.Post, $"/control/battles/{id}/save");
        unsuspected.Headers.Authorization = new AuthenticationHeaderValue("Bearer", session.Token.ToString());
        using var denied = await source.Http.SendAsync(unsuspected, cluster.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        using var peerRequest = new HttpRequestMessage(HttpMethod.Post, $"/internal/transfers/{id}/{Guid.NewGuid():D}/stage");
        peerRequest.Headers.Authorization = unsuspected.Headers.Authorization;
        peerRequest.Headers.Add("X-SpaceBattle-Node", "1");
        using var deniedPeer = await source.Http.SendAsync(peerRequest, cluster.Token);
        Assert.Equal(HttpStatusCode.Unauthorized, deniedPeer.StatusCode);

        cluster.InterceptTarget(target, async call =>
        {
            if (call.Operation != "stage")
                return false;
            var payload = (await JsonNode.ParseAsync(call.Context.Request.Body, cancellationToken: cluster.Token))!;
            payload["snapshot"]!["version"] = 999;
            using var response = await call.ForwardAsync(JsonContent.Create(payload));
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
            await call.RespondAsync(response);
            return true;
        });
        Assert.Equal("Aborted", Phase(await source.MoveAsync(id, target, Guid.NewGuid())));
        await source.WaitForStepAsync(id, 10);
        var path = Path.Combine(source.Directory, "6.json");
        await source.CrashAsync();
        var original = await File.ReadAllBytesAsync(path, cluster.Token);
        await File.WriteAllTextAsync(path, "corrupt", cluster.Token);
        await source.StartAsync();
        using (var unavailable = await source.ControlAsync(id, "/save"))
            Assert.Equal(HttpStatusCode.Conflict, unavailable.StatusCode);
        Assert.Equal("corrupt", await File.ReadAllTextAsync(path, cluster.Token));
        await source.CrashAsync();
        await File.WriteAllBytesAsync(path, original, cluster.Token);
        await source.StartAsync();
        Assert.Equal(10, (await source.CheckpointAsync(id)).Battle.Step);
    }

    [Fact]
    public async Task FailedAdmissionAndFailedFenceCanBeRetriedAfterStorageRecovers()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var (source, target) = (cluster.A, cluster.B);
        const int id = 8;
        await source.CreateAsync(id);
        await source.WaitForStepAsync(id, 10);
        using var a = await source.ConnectAsync(id, "alice");
        Assert.Equal(0, await a.SnapshotAsync());

        var path = Path.Combine(source.Directory, "8.json");
        var backup = path + ".backup";
        var packet = Guid.NewGuid();
        var progressPath = Path.Combine(source.Directory, "8.progress");
        Directory.Move(progressPath, progressPath + ".backup");
        await File.WriteAllTextAsync(progressPath, "blocked", cluster.Token);
        try
        {
            Assert.Equal("retryLater", await a.ReplyAsync(0, packet, AliceTurn));
        }
        finally
        {
            File.Delete(progressPath);
            Directory.Move(progressPath + ".backup", progressPath);
        }

        Assert.Equal("accepted", await a.ReplyAsync(0, packet, new AgentOrder(10, BattleOrderKind.RotateCounterClockwise)));
        var staged = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var continueTransfer = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        cluster.InterceptTarget(target, async call =>
        {
            if (call.Operation != "stage")
                return false;
            using var response = await call.ForwardAsync();
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            staged.TrySetResult();
            await continueTransfer.Task.WaitAsync(cluster.Token);
            await call.RespondAsync(response);
            return true;
        });

        var transfer = Guid.NewGuid();
        var request = source.ControlAsync(id, "/transfer", new { target = target.Id, transferId = transfer });
        await staged.Task.WaitAsync(cluster.Token);
        BlockJournal();
        try
        {
            continueTransfer.TrySetResult();
            using var failed = await request;
            Assert.Equal(HttpStatusCode.ServiceUnavailable, failed.StatusCode);
            Assert.Equal("Preparing", await source.StatusAsync(id, transfer));
            Assert.Equal("Staged", await target.StatusAsync(id, transfer));
            await source.WaitForLogAsync($"Awaiting a writable journal for transfer {transfer}.");
        }
        finally
        {
            continueTransfer.TrySetResult();
            UnblockJournal();
        }

        while (await source.StatusAsync(id, transfer) != "Aborted" || await target.StatusAsync(id, transfer) != "Aborted")
            await Task.Delay(20, cluster.Token);
        Assert.Equal("accepted", await a.ReplyAsync(0, packet, new AgentOrder(10, BattleOrderKind.RotateCounterClockwise)));
        var state = await source.CheckpointAsync(id);
        Assert.Equal(packet, Assert.Single(state.Accepted).MessageId);

        void BlockJournal()
        {
            File.Move(path, backup);
            Directory.CreateDirectory(path);
        }

        void UnblockJournal()
        {
            Directory.Delete(path);
            File.Move(backup, path);
        }
    }

    [Fact]
    public async Task FinishedBattleRetainsResultAfterProcessRestart()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var source = cluster.A;
        const int id = 7;
        await source.CreateAsync(id, new BattleConfig
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 3), new(20, 2, new(1, 1), 0, 3)]
        });
        using var before = await source.ConnectAsync(id, "alice");
        var finish = await before.NextAsync("battleFinished");
        Assert.Equal("draw", finish.GetProperty("status").GetString());
        await source.CrashAsync();
        await source.StartAsync();
        using var after = await source.ConnectAsync(id, "bob");
        Assert.Equal(finish.GetRawText(), (await after.NextAsync("battleFinished")).GetRawText());
        var saved = await source.CheckpointAsync(id);
        Assert.Equal(BattleStatus.Draw, saved.Battle.Status);
        Assert.All(saved.Battle.Ships, ship => Assert.False(ship.IsActive));
    }

    private static async Task ReplyWithRetry(MigrationCluster.Agent agent, int step, Guid messageId, AgentOrder order)
    {
        string receipt;
        do
        {
            receipt = await agent.ReplyAsync(step, messageId, order);
        } while (receipt == "retryLater");
        Assert.Equal("accepted", receipt);
    }

    internal static string? Phase(JsonElement response) => response.GetProperty("phase").GetString();

}
