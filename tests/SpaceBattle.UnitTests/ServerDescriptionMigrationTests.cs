using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class ServerDescriptionMigrationTests : IDisposable
{
    private readonly DirectoryInfo root = Directory.CreateTempSubdirectory();
    private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(30));
    private const string PeerKey = "server-description-private-link-key";
    private static readonly StartBattleRequest Request = new(1, 2, new BattleConfig
    {
        MovementFuelCost = 1,
        InitialShips = [new(10, 1, new(2, 2), 0, 5), new(20, 2, new(8, 8), Math.PI, 5)]
    });

    public void Dispose()
    {
        deadline.Dispose();
        root.Delete(recursive: true);
    }

    [Fact]
    public async Task WorkerHandoffsAroundMigrationKeepFifoAndReceiptsThroughRestartAndReturn()
    {
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        BattleOrder[] orders = [BattleOrder.Move(1, 10), BattleOrder.RotateCounterClockwise(1, 10)];
        await using var b = await Start(1, 3);
        await using var a = await Start(0, 2, b.Address);
        await a.Service.CreateAsync(1, Request, 2, null);
        await WaitAt(a, 10);
        Assert.Equal(ReplyReceipt.Accepted, (await a.Service.ReceiveAsync(1, 1, 0, first, orders)).Receipt);
        await ChangeWorker(a);
        var initial = await a.Service.CheckpointAsync(1);
        while (initial.Incoming.Length != 0)
        {
            await Task.Delay(5, deadline.Token);
            initial = await a.Service.CheckpointAsync(1);
        }
        Assert.Equal(first, Assert.Single(initial.Accepted).MessageId);
        Assert.Equal(first, Assert.Single(initial.Mailbox).MessageId);
        var local = b.Description;
        Assert.Equal(TransferPhase.Committed, (await a.Service.MoveAsync(1, new(1, Guid.NewGuid()))).Phase);
        Assert.False(a.HasBattle);
        Assert.True(b.HasBattle);
        Assert.Equal(local, b.Description);
        Assert.Equal(new ServerDescription(1, 1, 3, 5, 8000, 1), local);
        var moved = await b.Service.CheckpointAsync(1);
        Assert.Equal(JsonSerializer.Serialize(initial, GameState.Json), JsonSerializer.Serialize(moved, GameState.Json));
        await ChangeWorker(b);
        Assert.Equal(ReplyReceipt.Accepted, (await b.Service.ReceiveAsync(1, 1, 0, first, orders)).Receipt);
        Assert.Equal(ReplyReceipt.MessageIdConflict, (await b.Service.ReceiveAsync(1, 1, 0, first, [])).Receipt);
        Assert.Equal(ReplyReceipt.Accepted, (await b.Service.ReceiveAsync(1, 2, 0, second, [BattleOrder.Move(2, 20)])).Receipt);
        await WaitAt(b, 20);
        await b.DisposeAsync();

        await using var restarted = await Start(1, 4, a.Address);
        Assert.Equal(4, restarted.Description.Workers);
        Assert.Equal(TransferPhase.Committed, (await restarted.Service.MoveAsync(1, new(0, Guid.NewGuid()))).Phase);
        Assert.False(restarted.HasBattle);
        Assert.True(a.HasBattle);
        Assert.Equal(ReplyReceipt.Accepted, (await a.Service.ReceiveAsync(1, 1, 0, first, orders)).Receipt);
        var returned = await a.Service.CheckpointAsync(1);
        Assert.Equal(1, returned.BattleId);
        Assert.Null(returned.ReplyTimeout);
        Assert.Equal(2, returned.PacketCapacity);
        Assert.Equal([first, second], returned.Accepted.Select(p => p.MessageId));
        Assert.Equal(new Vector2D(3, 2), returned.Battle.Ships[0].Position);
        Assert.Equal(4, returned.Battle.Ships[0].Fuel);
        Assert.Equal(new Vector2D(7, 8), returned.Battle.Ships[1].Position);
        Assert.Equal([(10, BattleEventKind.ShipPositionChanged), (10, BattleEventKind.ShipDirectionChanged),
                (20, BattleEventKind.ShipPositionChanged)],
            returned.Battle.Events.Where(e => e.Kind is BattleEventKind.ShipPositionChanged or BattleEventKind.ShipDirectionChanged)
                .Select(e => (e.ShipId!.Value, e.Kind)));
    }

    [Fact]
    public async Task ReconcileUsesOriginalDescriptionAfterBothHostsChangeWorkerCounts()
    {
        var id = Guid.NewGuid();
        await using (var b = await Start(1, 2, failStatus: true))
        await using (var a = await Start(0, 2, b.Address))
        {
            await a.Service.CreateAsync(1, Request, 2, null);
            await WaitAt(a, 10);
            Assert.Equal(TransferPhase.Released, (await a.Service.MoveAsync(1, new(1, id))).Phase);
            Assert.Equal(TransferPhase.Staged, b.Service.GetStatus(1, id)!.Phase);
            Assert.False(a.HasBattle);
            Assert.False(b.HasBattle);
        }

        await using var target = await Start(1, 3);
        Assert.False(target.HasBattle);
        await using var source = await Start(0, 4, target.Address);
        Assert.Equal(4, source.Description.Workers);
        while (source.Service.GetStatus(1, id)!.Phase != TransferPhase.Committed)
            await Task.Delay(10, deadline.Token);
        Assert.False(source.HasBattle);
        Assert.True(target.HasBattle);
        Assert.Equal(10, (await target.Service.CheckpointAsync(1)).Battle.Step);
    }

    [Fact]
    public async Task RepeatedOffersMustMatchTheDurableReservationIncludingPresenceOfDescription()
    {
        var ticket = new TransferTicket(Guid.NewGuid(), 1, 0, 1, 1);
        var description = ServerDescription.Create(0, 4, 2, null);
        var changed = description with { Workers = 3 };
        var state = GameState.Create(1, 1, 2, new Battle(Request.Config), 2) with
        {
            Player1Login = "alice", Player2Login = "bob"
        };
        await using (var b = await Start(1, 2))
            Assert.Equal(TransferPhase.Staged, (await b.Service.IncomingAsync("stage", ticket, state, description))!.Phase);

        await using var target = await Start(1, 3);
        var service = target.Service;
        Assert.Equal(TransferPhase.Staged, (await service.IncomingAsync("stage", ticket, state, description))!.Phase);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.IncomingAsync("stage", ticket, state, changed));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.IncomingAsync("stage", ticket, state with { PacketCapacity = 5 }, description));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.IncomingAsync("commit", ticket, state));
        await Assert.ThrowsAsync<InvalidDataException>(() => service.IncomingAsync("commit", ticket, state, changed));
        Assert.False(target.HasBattle);
        for (var i = 0; i < 2; i++)
            Assert.Equal(TransferPhase.Committed, (await service.IncomingAsync("commit", ticket, state, description))!.Phase);
        await Assert.ThrowsAsync<InvalidDataException>(() => service.IncomingAsync("commit", ticket, state, changed));
        Assert.Equal(TransferPhase.Committed, (await service.IncomingAsync("abort", ticket, null))!.Phase);
        Assert.Equal(1, target.Scheduler.GetWorkerLoads().Sum(load => load.AssignedBattles));
    }

    private sealed record LegacyOffer(TransferTicket Ticket, GameState Snapshot);

    [Fact]
    public async Task IncompatibleOffersAndStrictOldReceiverAbortBeforeReleaseAndSourceKeepsPlaying()
    {
        await using var cluster = await MigrationCluster.StartAsync();
        var (a, b) = (cluster.A, cluster.B);
        await a.CreateAsync(1);
        await a.WaitForStepAsync(1, 10);
        using var alice = await a.ConnectAsync(1, "alice");
        using var bob = await a.ConnectAsync(1, "bob");
        Assert.Equal(0, await alice.SnapshotAsync());
        Assert.Equal(0, await bob.SnapshotAsync());
        var packet = Guid.NewGuid();
        Assert.Equal("accepted", await alice.ReplyAsync(0, packet, new AgentOrder(10, BattleOrderKind.Move)));
        foreach (var field in new[] { "version", "nodeId", "snapshotVersion", "legacy" })
        {
            var inspected = false;
            cluster.InterceptTarget(b, async call =>
            {
                if (call.Operation != "stage")
                    return false;
                var payload = (await JsonNode.ParseAsync(call.Context.Request.Body, cancellationToken: cluster.Token))!;
                var description = payload["sourceDescription"]!;
                Assert.Equal("""{"version":1,"nodeId":0,"workers":2,"incomingCapacity":2,"replyTimeoutMs":60000,"snapshotVersion":1}""",
                    description.ToJsonString());
                Assert.DoesNotContain(MigrationCluster.Alice, payload.ToJsonString());
                if (field == "legacy")
                {
                    Assert.Throws<JsonException>(() => payload.Deserialize<LegacyOffer>(GameState.Json));
                    payload.AsObject().Remove("sourceDescription");
                    var legacy = payload.Deserialize<LegacyOffer>(GameState.Json)!;
                    legacy.Snapshot.Validate();
                    Assert.Null(payload.Deserialize<TransferOffer>(GameState.Json)!.SourceDescription);
                    call.Context.Response.StatusCode = StatusCodes.Status400BadRequest;
                }
                else
                {
                    description[field] = 999;
                    using var response = await call.ForwardAsync(JsonContent.Create(payload));
                    Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
                    await call.RespondAsync(response);
                }
                inspected = true;
                return true;
            });
            var result = await a.MoveAsync(1, b, Guid.NewGuid());
            Assert.True(inspected);
            Assert.Equal("Aborted", result.GetProperty("phase").GetString());
            using var denied = await b.ControlAsync(1, "/save");
            Assert.True(denied.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Conflict);
        }
        Assert.Equal("accepted", await alice.ReplyAsync(0, packet, new AgentOrder(10, BattleOrderKind.Move)));
        Assert.Equal("accepted", await bob.ReplyAsync(0, Guid.NewGuid()));
        var resumed = await a.WaitForStepAsync(1, 20);
        Assert.Equal(new Vector2D(6, 5), resumed.Battle.Ships[0].Position);
        Assert.Equal(2, resumed.Accepted.Length);
    }

    private async Task WaitAt(Host host, int step)
    {
        while ((await host.Service.CheckpointAsync(1)).Battle.Step < step)
            await Task.Delay(5, deadline.Token);
    }

    private async Task ChangeWorker(Host host)
    {
        int Owner() => Assert.Single(host.Scheduler.GetWorkerLoads(), load => load.AssignedBattles == 1).WorkerId;
        var before = Owner();
        Assert.True(await host.Scheduler.RemoveWorkerAsync(before).WaitAsync(deadline.Token));
        Assert.NotEqual(before, Owner());
    }

    private async Task<Host> Start(int node, int workers, string peer = "http://127.0.0.1:1", bool failStatus = false)
    {
        var directory = Path.Combine(root.FullName, node.ToString());
        var app = Program.Build([
            $"--BattleServer:NodeId={node}", $"--BattleServer:Workers={workers}", "--BattleServer:Port=0",
            $"--BattleServer:IncomingCapacity={(node == 0 ? 2 : 5)}", $"--BattleServer:ReplyTimeoutMs={(node == 0 ? -1 : 8000)}",
            $"--BattleServer:DataDirectory={directory}", $"--BattleServer:ManagementToken={Guid.NewGuid():N}",
            "--BattleServer:AlicePassword=secret-a", "--BattleServer:BobPassword=secret-b",
            $"--BattleServer:Peers:{1 - node}:Address={peer}", $"--BattleServer:Peers:{1 - node}:Token={PeerKey}",
            "--Logging:LogLevel:Default=Error"
        ]);
        if (failStatus)
            app.Use(async (HttpContext context, RequestDelegate next) =>
            {
                if (Equals(context.Request.RouteValues["operation"], "status"))
                    context.Response.StatusCode = 503;
                else
                    await next(context);
            });
        await app.StartAsync(deadline.Token);
        return new Host(app, directory);
    }

    private sealed class Host(WebApplication app, string directory) : IAsyncDisposable
    {
        internal string Address => app.Urls.Single();
        internal BattleMigration Service => app.Services.GetRequiredService<BattleMigration>();
        internal BattleScheduler Scheduler => app.Services.GetRequiredService<BattleScheduler>();
        internal bool HasBattle => Scheduler.Receiver.IsParticipant(1, 1);
        internal ServerDescription Description => JsonSerializer.Deserialize<ServerDescription>(
            File.ReadAllText(Path.Combine(directory, "server.json")), GameState.Json)!;

        private bool disposed;

        public async ValueTask DisposeAsync()
        {
            if (disposed)
                return;
            disposed = true;
            await app.StopAsync();
            await app.DisposeAsync();
        }
    }
}
