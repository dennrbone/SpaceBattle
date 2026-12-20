using System.Collections.Concurrent;
using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.Logging;
using SpaceBattle.Core;
using SpaceBattle.WebSockets;
using Xunit.Abstractions;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleAgentEndpointTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { Converters = { new JsonStringEnumConverter() } };
    private readonly ITestOutputHelper output;
    private readonly SpaceBattleServer server = new();
    private readonly BattleAgentSnapshots snapshots = new(outgoingCapacity: 2);
    private readonly BattleScheduler scheduler;
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
    private readonly WebApplication app;
    private readonly AuthSession alice, bob, outsider;
    private SendGate? sendGate;
    private ReceiveGate? receiveGate;
    private CancellationToken Token => timeout.Token;
    private const int BattleId = 1;
    private const int WorkerCount = 4;

    public BattleAgentEndpointTests(ITestOutputHelper output)
    {
        this.output = output;
        scheduler = new BattleScheduler(WorkerCount, snapshots, pendingPacketCapacity: 1);
        alice = Login("alice");
        bob = Login("bob");
        outsider = Login("outsider");

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        app = builder.Build();
        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            var sending = context.Request.Query.ContainsKey("holdSend") ? sendGate : null;
            var receiving = context.Request.Query.ContainsKey("holdReceive") ? receiveGate : null;
            if (sending is not null || receiving is not null)
                context.Features.Set<IHttpWebSocketFeature>(
                    new GatedWebSocketFeature(context.Features.Get<IHttpWebSocketFeature>()!, sending, receiving));
            await next(context);
        });
        app.MapBattleAgents(server, scheduler, snapshots);
    }

    private AuthSession Login(string login) => server.Login(server.RegisterPlayer(login, "pw").Login, "pw");
    public Task InitializeAsync() => app.StartAsync(Token);

    public async Task DisposeAsync()
    {
        await app.StopAsync().WaitAsync(TimeSpan.FromSeconds(10));
        await app.DisposeAsync();
        scheduler.Dispose();
        timeout.Dispose();
    }

    [Fact]
    public async Task ForwardsWholePacketsWithSessionIdentitiesIncludingEmptyOrders()
    {
        var battle = CreateBattle();
        using var firstTick = HoldTick(battle, 1);
        var game = Start(battle);
        await firstTick.Entered.WaitAsync(Token);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        var initial = await a.Snapshot(0);
        Assert.Equal(initial.Ships, (await b.Snapshot(0)).Ships);

        var id = Guid.NewGuid();
        var packet = JsonSerializer.SerializeToUtf8Bytes(new
        {
            Type = "orders", BattleId, ReplyToStep = 0, MessageId = id, PlayerId = bob.PlayerId,
            Orders = new[] { new { ShipId = 10, Kind = "Move", PlayerId = bob.PlayerId },
                             new { ShipId = 20, Kind = "Move", PlayerId = bob.PlayerId } }
        }, Json);
        await a.Socket.SendAsync(packet.AsMemory(0, 9), WebSocketMessageType.Text, false, Token);
        await a.Socket.SendAsync(packet.AsMemory(9), WebSocketMessageType.Text, true, Token);
        await a.Receipt(0, id, "accepted");
        await SendUntilAccepted(b, 0, []);
        await firstTick.ReleaseAndWaitForOrder(battle, Token);

        var next = await a.Snapshot(2);
        Assert.Equal(new Vector2D(3, 2), next.Ships[0].Position);
        Assert.Equal(initial.Ships[1].Position, next.Ships[1].Position);
        await b.Snapshot(next.Step);
        var final = await game.StopAsync().WaitAsync(Token);
        await Task.WhenAll(a.Finished("stopped", "stopped", final.Step), b.Finished("stopped", "stopped", final.Step));
        Assert.Contains(battle.Events, e => e.Kind == BattleEventKind.OrderRejected
            && e.RejectionReason == OrderResult.ShipNotOwnedByPlayer && e.PlayerId == alice.PlayerId);
    }

    [Fact]
    public async Task RejectsInvalidSessionsAndNonParticipantsBeforeUpgrade()
    {
        var game = Start(CreateBattle());
        using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
        using var response = await http.GetAsync(app.Urls.Single() + "/ws/battles/1", Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await Denied(null, HttpStatusCode.Unauthorized);
        await Denied("Basic abc", HttpStatusCode.Unauthorized);
        await Denied("Bearer unknown", HttpStatusCode.Unauthorized);
        await Denied($"Bearer {Guid.NewGuid()}", HttpStatusCode.Unauthorized);
        await Denied($"Bearer {outsider.Token}", HttpStatusCode.Forbidden);
        await Denied($"Bearer {alice.Token}", HttpStatusCode.Forbidden, 999);
        Assert.Null(scheduler.Receiver.GetOpenRequest(BattleId, outsider.PlayerId));
        Assert.False(scheduler.Receiver.IsParticipant(BattleId, outsider.PlayerId));
        await game.StopAsync().WaitAsync(Token);
        await Denied($"Bearer {outsider.Token}", HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RejectsMalformedAndMisroutedPacketsWithoutChangingTheOpenRequest()
    {
        Start(CreateBattle());
        var id = Guid.NewGuid();
        await Invalid("{", WebSocketCloseStatus.InvalidPayloadData);
        await Invalid("{}", WebSocketCloseStatus.InvalidPayloadData);
        await Invalid("null");
        await Invalid($$"""{"battleId":1,"replyToStep":0,"messageId":"{{id}}","orders":[]}""", WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"type":"battleSnapshot","battleId":1,"replyToStep":0,"messageId":"{{id}}","orders":[]}""");
        await Invalid("""{"type":"orders","battleId":1,"replyToStep":0,"messageId":"invalid","orders":[]}""",
            WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"type":"orders","battleId":1,"battleId":1,"replyToStep":0,"messageId":"{{id}}","orders":[]}""",
            WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"type":"orders","battleId":1,"replyToStep":0,"messageId":"{{id}}","orders":[{"shipId":10,"kind":0}]}""",
            WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"type":"orders","battleId":1,"replyToStep":0,"messageId":"{{id}}","orders":null}""");
        await Invalid($$"""{"type":"orders","battleId":1,"replyToStep":0,"messageId":"{{id}}","orders":[null]}""");
        await Invalid($$"""{"type":"orders","battleId":1,"messageId":"{{id}}","orders":[]}""", WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"type":"orders","battleId":1,"replyToStep":0,"messageId":"{{id}}","orders":[{"shipId":10}]}""",
            WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"type":"orders","battleId":2,"replyToStep":0,"messageId":"{{id}}","orders":[]}""");
        await Invalid($$"""{"type":"orders","battleId":1,"replyToStep":0,"messageId":"{{Guid.Empty}}","orders":[]}""");
        await Invalid("[]", WebSocketCloseStatus.InvalidMessageType, WebSocketMessageType.Binary);
        await Invalid(new string(' ', 65536), WebSocketCloseStatus.MessageTooBig, end: false);
        using var a = await Connect(alice);
        await a.Snapshot(0);
        await a.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task RejectsInvalidUtf8WithoutLosingTheBattle()
    {
        Start(CreateBattle());
        using var a = await Connect(alice);
        await a.Snapshot(0);
        await a.Socket.SendAsync(new byte[] { 0xff }, WebSocketMessageType.Text, true, Token);
        await a.ExpectClose(WebSocketCloseStatus.InvalidPayloadData);
        using var retry = await Connect(alice);
        await retry.Snapshot(0);
        await retry.Socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task ReplyToSnapshot100AtTick110ResumesWithoutBlockingAnotherBattle()
    {
        var slow = CreateBattle(100);
        var game = Start(slow, worker: 0);
        using var a = await Connect(alice);
        await a.Snapshot(100);
        await SendUntilAccepted(a, 100, Move);
        await WaitForWaiting(worker: 0);

        Start(CreateBattle(), id: 2, worker: 0);
        using var otherA = await Connect(alice, 2);
        using var otherB = await Connect(bob, 2);
        await Task.WhenAll(otherA.Snapshot(0), otherB.Snapshot(0));
        await Task.WhenAll(SendUntilAccepted(otherA, 0, Move), SendUntilAccepted(otherB, 0, []));
        Assert.Equal(new Vector2D(3, 2), (await otherA.Snapshot()).Ships[0].Position);

        using var b = await Connect(bob);
        var open = await b.Snapshot(100);
        Assert.Equal(new Vector2D(2, 2), open.Ships[0].Position);
        await SendUntilAccepted(b, 100, [new { ShipId = 20, Kind = "RotateClockwise" }]);
        var atLimit = await a.Snapshot(110);
        Assert.Equal(new Vector2D(3, 2), atLimit.Ships[0].Position);
        Assert.Equal(Math.PI / 2, atLimit.Ships[1].Direction, precision: 8);
        Assert.Contains(atLimit.Meteorites, m => m.Position.X > 0);
        await b.Snapshot(110);
        await game.StopAsync().WaitAsync(Token);
    }

    [Fact]
    public async Task RocketFinishesTheBattleWhileTheOtherAgentIsStillWaitingToReply()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 20, Height = 20,
            InitialShips = [new(10, alice.PlayerId, new(2, 2), 0, 5, 1),
                            new(20, bob.PlayerId, new(10, 2), Math.PI, 5)],
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(0, 10), 0)]
        });
        using var firstTick = HoldTick(battle, 1);
        var game = Start(battle);
        await firstTick.Entered.WaitAsync(Token);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        await Task.WhenAll(a.Snapshot(0), b.Snapshot(0));
        object[] fire = [new { ShipId = 10, Kind = "Fire" }];
        var id = await SendUntilAccepted(a, 0, fire);
        firstTick.Release();

        var final = await game.Completion.WaitAsync(Token);
        Assert.Equal(BattleEndReason.Natural, game.EndReason);
        Assert.Equal(BattleStatus.Won, final.Status);
        Assert.Equal(alice.PlayerId, final.WinnerPlayerId);
        Assert.InRange(final.Step, 2, 10);
        await Task.WhenAll(a.Finished("won", "natural", final.Step, alice.PlayerId),
            b.Finished("won", "natural", final.Step, alice.PlayerId));
        await Reject(b, 0, ReplyReceipt.BattleClosed);
        await a.Reply(0, id, fire);
        await a.Receipt(0, id, "accepted");
        await a.Reply(1, id, fire);
        await a.Receipt(1, id, "rejected", ReplyReceipt.MessageIdConflict);
        Assert.Equal(0, a.PendingSnapshots);
        Assert.Equal(0, b.PendingSnapshots);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.RocketFired);
    }

    [Fact]
    public async Task DrawIsDeliveredToBothAgentsAndReplayedAfterReconnect()
    {
        var battle = new Battle(new BattleConfig
        {
            InitialShips = [new(10, alice.PlayerId, new(2, 2), 0, 5),
                            new(20, bob.PlayerId, new(2, 2), Math.PI, 5)],
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(0, 5), 0)]
        });
        using var firstTick = HoldTick(battle, 1);
        var game = Start(battle);
        await firstTick.Entered.WaitAsync(Token);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        await Task.WhenAll(a.Snapshot(0), b.Snapshot(0));
        firstTick.Release();
        var final = await game.Completion.WaitAsync(Token);
        Assert.Equal(BattleStatus.Draw, final.Status);
        var delivered = await Task.WhenAll(a.Finished("draw", "natural", final.Step), b.Finished("draw", "natural", final.Step));
        Assert.All(delivered, snapshot => Assert.Equal(final.Ships, snapshot!.Ships));
        using var reconnected = await Connect(bob);
        Assert.Equal(final.Ships, (await reconnected.Finished("draw", "natural", final.Step))!.Ships);
    }

    [Fact]
    public async Task FaultAfterPartialExecutionPublishesNoSnapshotAndKeepsAdmissionReceipt()
    {
        var battle = CreateBattle();
        using var firstTick = HoldTick(battle, 1);
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.ShipPositionChanged)
                throw new InvalidOperationException("test failure after moving the ship");
        };
        var game = Start(battle);
        await firstTick.Entered.WaitAsync(Token);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        await Task.WhenAll(a.Snapshot(0), b.Snapshot(0));
        var id = await SendUntilAccepted(a, 0, Move);
        firstTick.Release();
        await Assert.ThrowsAsync<InvalidOperationException>(() => game.Completion.WaitAsync(Token));
        var delivered = await Task.WhenAll(a.Finished("faulted", "faulted", 1), b.Finished("faulted", "faulted", 1));
        Assert.All(delivered, snapshot => Assert.Null(snapshot));
        using var retry = await Connect(alice);
        Assert.Null(await retry.Finished("faulted", "faulted", 1));
        await retry.Reply(0, id, Move);
        await retry.Receipt(0, id, "accepted");
    }

    [Fact]
    public async Task PublishesToAgentsAlreadyConnectedAndReportsUnpublishedSteps()
    {
        var blocking = CreateBattle();
        using var firstTick = HoldTick(blocking, 1);
        Start(blocking, id: 2, worker: 0);
        await firstTick.Entered.WaitAsync(Token);
        Start(CreateBattle(), worker: 0);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        foreach (var agent in new[] { a, b })
        {
            var id = Guid.NewGuid();
            await agent.Reply(0, id, []);
            await agent.Receipt(0, id, "rejected", ReplyReceipt.NotPublished);
        }
        firstTick.Release();
        await Task.WhenAll(a.Snapshot(0), b.Snapshot(0));
        snapshots.Enqueue(scheduler.Receiver.GetOpenRequest(BattleId, alice.PlayerId)!);
        await Reject(a, 1, ReplyReceipt.NotPublished, 0);
        await Reject(b, 1, ReplyReceipt.NotPublished, 0);
        Assert.Equal(0, a.PendingSnapshots);
        Assert.Equal(0, b.PendingSnapshots);
    }

    [Fact]
    public async Task DistinguishesClosedUnknownFutureAndDuplicateGenerations()
    {
        Start(CreateBattle(100));
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        await Task.WhenAll(a.Snapshot(100), b.Snapshot(100));
        await WaitForWaiting(worker: 1);

        await Reject(a, 101, ReplyReceipt.NotPublished, 100);
        await Reject(a, 99, ReplyReceipt.UnknownGeneration, 100);
        await Reject(a, 100, ReplyReceipt.TooManyOrders, null, Enumerable.Repeat(Move[0], 33).ToArray());
        await SendUntilAccepted(a, 100, []);
        await Reject(a, 100, ReplyReceipt.AlreadyReplied);
        await SendUntilAccepted(b, 100, []);
        await Task.WhenAll(a.Snapshot(110), b.Snapshot(110));

        await Reject(a, 100, ReplyReceipt.ClosedGeneration, 110);
        await Reject(a, 101, ReplyReceipt.UnknownGeneration, 110);
        await Reject(a, 111, ReplyReceipt.NotPublished, 110);
    }

    [Fact]
    public async Task RetryLaterLeavesConnectionOpenAndPassesRetryToReceiverDuringTransfer()
    {
        var battle = CreateBattle(100);
        using var tick = HoldTick(battle, 101);
        var commandWorkers = new ConcurrentQueue<string?>();
        battle.EventRecorded += e =>
        {
            if (e.Kind == BattleEventKind.OrderReceived)
                commandWorkers.Enqueue(Thread.CurrentThread.Name);
        };
        var game = Start(battle, worker: 0);
        await tick.Entered.WaitAsync(Token);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        await Task.WhenAll(a.Snapshot(100), b.Snapshot(100));

        var move = game.MoveToAsync(1);
        Assert.False(move.IsCompleted);
        await SendUntilAccepted(a, 100, Move);
        var id = Guid.NewGuid();
        await b.Reply(100, id, [new { ShipId = 20, Kind = "Move" }]);
        await b.Receipt(100, id, "retryLater");
        Assert.Empty(commandWorkers);

        tick.Release();
        Assert.True(await move.WaitAsync(Token));
        await b.Reply(100, id, [new { ShipId = 20, Kind = "Move" }]);
        await b.Receipt(100, id, "accepted");
        var updated = await a.Snapshot();
        await b.Snapshot(updated.Step);
        Assert.Equal(new Vector2D(3, 2), updated.Ships[0].Position);
        Assert.Equal(new Vector2D(89, 90), updated.Ships[1].Position);
        Assert.Equal<string?>(new[] { "Battle worker 1", "Battle worker 1" }, commandWorkers);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ReconnectAfterAdmissionAndBeforeDeliveryReplaysWithoutExecutingTwice(bool closeBattle)
    {
        var battle = CreateBattle();
        var game = Start(battle);
        sendGate = new SendGate(message => message.GetProperty("type").GetString() == "ordersReceipt");
        using var original = await Connect(alice, holdSend: true);
        await original.Snapshot(0);
        var id = Guid.NewGuid();
        await original.Reply(0, id, Move);
        var held = await sendGate.Entered.WaitAsync(Token);
        Assert.Equal("accepted", held.GetProperty("status").GetString());
        original.Socket.Abort();
        BattleSnapshot? final = closeBattle ? await game.StopAsync().WaitAsync(Token) : null;

        using var replacement = await Connect(server.Login("alice", "pw"));
        if (final is null)
            await replacement.Snapshot(0);
        else
            Assert.Equal(final.Ships, (await replacement.Finished("stopped", "stopped", final.Step))!.Ships);
        await replacement.Reply(0, id, Move);
        await replacement.Receipt(0, id, "accepted");
        await sendGate.Cancelled.WaitAsync(Token);
        await replacement.Reply(0, id, [new { ShipId = 10, Kind = "Fire" }]);
        await replacement.Receipt(0, id, "rejected", ReplyReceipt.MessageIdConflict);
        if (closeBattle)
            await Reject(replacement, 0, ReplyReceipt.BattleClosed);
        await game.StopAsync().WaitAsync(Token);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.OrderReceived);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.ShipPositionChanged);
    }

    [Fact]
    public async Task NewConnectionReplacesThePreviousSocketForTheSamePlayerAndBattle()
    {
        Start(CreateBattle());
        receiveGate = new ReceiveGate();
        using var original = await Connect(alice, holdReceive: true);
        await original.Snapshot(0);
        var staleId = Guid.NewGuid();
        await original.Reply(0, staleId, Move);
        await receiveGate.Entered.WaitAsync(Token);
        try
        {
            using var replacement = await Connect(alice);
            await replacement.Snapshot(0);
            receiveGate.Release();
            await SendUntilAccepted(replacement, 0, []);
            await original.ExpectDisconnected();
            await Reject(replacement, 0, ReplyReceipt.AlreadyReplied, orders: Move);
        }
        finally
        {
            receiveGate.Release();
        }
    }

    [Fact]
    public async Task ConcurrentAttachmentsRetireBothSupersededConnections()
    {
        var original = snapshots.TryAttach(BattleId, alice.PlayerId)!;
        var first = new TaskCompletionSource<AgentConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource<AgentConnection>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (original.AdmissionGate)
        {
            QueueAttachment(first);
            QueueAttachment(second);
        }

        var replacements = await Task.WhenAll(first.Task, second.Task).WaitAsync(Token);
        Assert.True(original.Ended.IsCompletedSuccessfully);
        var current = Assert.Single(replacements, connection => !connection.Ended.IsCompleted);
        foreach (var replaced in replacements.Where(connection => connection != current).Append(original))
        {
            Assert.True(replaced.Ended.IsCompletedSuccessfully);
            snapshots.Detach(BattleId, alice.PlayerId, replaced);
        }
        var snapshot = CreateBattle().GetSnapshot();
        snapshots.Enqueue(new BattleSnapshotRequest(BattleId, alice.PlayerId, bob.PlayerId, snapshot));
        Assert.Same(snapshot, Assert.IsType<SnapshotMessage>(await current.Outgoing.ReadAsync(Token)).Snapshot);

        void QueueAttachment(TaskCompletionSource<AgentConnection> result)
        {
            var thread = new Thread(() => result.SetResult(snapshots.TryAttach(BattleId, alice.PlayerId)!))
            {
                IsBackground = true
            };
            thread.Start();
            Assert.True(SpinWait.SpinUntil(() => (thread.ThreadState & ThreadState.WaitSleepJoin) != 0,
                TimeSpan.FromSeconds(5)));
        }
    }

    [Fact]
    public async Task SlowSocketWithFullQueueDisconnectsAndRecoversTheStillOpenSnapshot()
    {
        var game = Start(CreateBattle(), worker: 0);
        sendGate = new SendGate(message => message.TryGetProperty("snapshot", out _));
        using var slow = await Connect(alice, holdSend: true);
        await sendGate.Entered.WaitAsync(Token);

        Start(CreateBattle(), id: 2, worker: 0);
        using var a = await Connect(alice, 2);
        using var b = await Connect(bob, 2);
        await Task.WhenAll(a.Snapshot(0), b.Snapshot(0));
        await Task.WhenAll(SendUntilAccepted(a, 0, Move), SendUntilAccepted(b, 0, []));
        await a.Snapshot();

        var id = Guid.NewGuid();
        await slow.Reply(0, id, Move);
        await slow.Reply(0, id, Move);
        await slow.Reply(0, id, Move);
        await sendGate.Cancelled.WaitAsync(Token);
        await slow.ExpectDisconnected();

        using var retry = await Connect(alice);
        Assert.Equal(new Vector2D(2, 2), (await retry.Snapshot(0)).Ships[0].Position);
        await retry.Reply(0, id, Move);
        await retry.Receipt(0, id, "accepted");
        Assert.Equal(new Vector2D(3, 2), (await game.StopAsync().WaitAsync(Token)).Ships[0].Position);
    }

    [Fact]
    public async Task ServerShutdownCancelsIdleAndBlockedSocketOperations()
    {
        Start(CreateBattle());
        sendGate = new SendGate(_ => true);
        using var a = await Connect(alice, holdSend: true);
        using var b = await Connect(bob);
        await sendGate.Entered.WaitAsync(Token);
        await b.Snapshot(0);
        await app.StopAsync(Token);
        await sendGate.Cancelled.WaitAsync(Token);
        await Task.WhenAll(a.ExpectDisconnected(), b.ExpectDisconnected());
    }

    [Fact]
    public void SnapshotQueueRejectsInvalidCapacity() =>
        Assert.Throws<ArgumentOutOfRangeException>(() => new BattleAgentSnapshots(0));

    private static readonly object[] Move = [new { ShipId = 10, Kind = "Move" }];

    private Battle CreateBattle(int step = 0, bool meteorites = true)
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 100, Height = 100,
            InitialShips = [new(10, alice.PlayerId, new(2, 2), 0, 100), new(20, bob.PlayerId, new(90, 90), Math.PI, 100)],
            MeteoriteSpawnPeriod = meteorites ? 1 : null,
            MeteoriteSpawns = [new(new(0, 50), 0)]
        });
        for (var index = 0; index < step; index++)
            battle.AdvanceStep();
        return battle;
    }

    private GameProxy Start(Battle battle, int id = BattleId, int? worker = null) =>
        scheduler.StartBattle(id, alice.PlayerId, bob.PlayerId, battle, worker);

    private async Task WaitForWaiting(int worker)
    {
        while (scheduler.GetWorkerLoads().Single(load => load.WorkerId == worker).WaitingBattles == 0)
            await Task.Delay(1, Token);
    }

    private static TickHold HoldTick(Battle battle, int step)
    {
        var hold = new TickHold();
        battle.EventRecorded += e =>
        {
            if (battle.Step == step && e.Kind == BattleEventKind.MeteoriteSpawned)
                hold.Block();
        };
        return hold;
    }

    private sealed class TickHold : IDisposable
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => entered.Task;
        public void Block()
        {
            entered.SetResult();
            released.Task.WaitAsync(TimeSpan.FromSeconds(15)).GetAwaiter().GetResult();
        }
        public void Release() => released.TrySetResult();
        public void Dispose() => Release();

        public async Task ReleaseAndWaitForOrder(Battle battle, CancellationToken token)
        {
            var executed = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            battle.EventRecorded += OnEvent;
            Release();
            Assert.Equal(1, await executed.Task.WaitAsync(token));

            void OnEvent(BattleEvent e)
            {
                if (e.Kind != BattleEventKind.ShipPositionChanged)
                    return;
                battle.EventRecorded -= OnEvent;
                executed.SetResult(battle.Step);
            }
        }
    }

    private Uri Address(int id, bool holdSend = false, bool holdReceive = false)
    {
        var address = new UriBuilder(app.Urls.Single()) { Scheme = "ws", Path = $"/ws/battles/{id}" };
        if (holdSend)
            address.Query = "holdSend=1";
        if (holdReceive)
            address.Query = "holdReceive=1";
        return address.Uri;
    }

    private async Task Denied(string? authorization, HttpStatusCode expected, int target = BattleId)
    {
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.CollectHttpResponseDetails = true;
        if (authorization != null)
            socket.Options.SetRequestHeader("Authorization", authorization);
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(Address(target), Token));
        Assert.Equal(expected, socket.HttpStatusCode);
    }

    private Task<Agent> Connect(AuthSession session, int target = BattleId, bool holdSend = false, bool holdReceive = false) =>
        Agent.Connect(Address(target, holdSend, holdReceive), session, target, Token);

    private async Task Invalid(string text, WebSocketCloseStatus status = WebSocketCloseStatus.PolicyViolation,
        WebSocketMessageType type = WebSocketMessageType.Text, bool end = true)
    {
        using var agent = await Connect(alice);
        await agent.Snapshot(0);
        await agent.Socket.SendAsync(Encoding.UTF8.GetBytes(text), type, end, Token);
        await agent.ExpectClose(status);
    }

    private static async Task<Guid> SendUntilAccepted(Agent agent, int step, object[] orders)
    {
        var id = Guid.NewGuid();
        while (true)
        {
            await agent.Reply(step, id, orders);
            if (await agent.ReadStatus(step, id) == "accepted")
                return id;
            Assert.Equal("retryLater", agent.LastReceipt.GetProperty("status").GetString());
            await Task.Yield();
        }
    }

    private static async Task Reject(Agent agent, int step, ReplyReceipt reason, int? expected = null, object[]? orders = null)
    {
        var id = Guid.NewGuid();
        await agent.Reply(step, id, orders ?? []);
        await agent.Receipt(step, id, "rejected", reason, expected);
    }

    private sealed class Agent(ClientWebSocket socket, int battleId, CancellationToken token) : IDisposable
    {
        private readonly Queue<JsonElement> messages = new();
        private readonly byte[] buffer = new byte[128 * 1024];
        public ClientWebSocket Socket => socket;
        public JsonElement LastReceipt { get; private set; }
        public int PendingSnapshots => messages.Count;

        public static async Task<Agent> Connect(Uri address, AuthSession session, int battleId, CancellationToken token)
        {
            var socket = new ClientWebSocket();
            try
            {
                socket.Options.Proxy = null;
                socket.Options.SetRequestHeader("Authorization", $"Bearer {session.Token}");
                await socket.ConnectAsync(address, token);
                return new Agent(socket, battleId, token);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        public Task Reply(int step, Guid id, object[] orders) =>
            socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new
            {
                Type = "orders", BattleId = battleId, ReplyToStep = step, MessageId = id, Orders = orders
            }, Json), WebSocketMessageType.Text, true, token);

        private async Task<JsonElement> Read()
        {
            var count = 0;
            ValueWebSocketReceiveResult result;
            do
            {
                result = await socket.ReceiveAsync(buffer.AsMemory(count), token);
                Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                count += result.Count;
            } while (!result.EndOfMessage);
            return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, count));
        }

        public async Task<BattleSnapshot> Snapshot(int? step = null)
        {
            var root = messages.TryDequeue(out var saved) ? saved : await Read();
            Assert.Equal("battleSnapshot", root.GetProperty("type").GetString());
            var snapshot = root.GetProperty("snapshot").Deserialize<BattleSnapshot>(Json)!;
            Assert.Equal(battleId, root.GetProperty("battleId").GetInt32());
            Assert.Equal(step ?? snapshot.Step, root.GetProperty("step").GetInt32());
            Assert.Equal(step ?? snapshot.Step, snapshot.Step);
            return snapshot;
        }

        public async Task<BattleSnapshot?> Finished(string status, string reason, int step, int? winner = null)
        {
            var root = messages.TryDequeue(out var saved) ? saved : await Read();
            Assert.Equal("battleFinished", root.GetProperty("type").GetString());
            Assert.Equal(battleId, root.GetProperty("battleId").GetInt32());
            Assert.Equal(step, root.GetProperty("step").GetInt32());
            Assert.Equal(status, root.GetProperty("status").GetString());
            Assert.Equal(reason, root.GetProperty("reason").GetString());
            Assert.Equal(winner, root.GetProperty("winnerPlayerId").Deserialize<int?>());
            return root.GetProperty("snapshot").Deserialize<BattleSnapshot>(Json);
        }

        public async Task<string> ReadStatus(int step, Guid id)
        {
            while (true)
            {
                var root = await Read();
                if (root.GetProperty("type").GetString() != "ordersReceipt")
                {
                    messages.Enqueue(root);
                    continue;
                }
                Assert.Equal(battleId, root.GetProperty("battleId").GetInt32());
                Assert.Equal(step, root.GetProperty("replyToStep").GetInt32());
                Assert.Equal(id, root.GetProperty("messageId").GetGuid());
                LastReceipt = root;
                return root.GetProperty("status").GetString()!;
            }
        }

        public async Task Receipt(int step, Guid id, string status, ReplyReceipt? reason = null, int? expected = null)
        {
            Assert.Equal(status, await ReadStatus(step, id));
            Assert.Equal(reason is { } rejection ? JsonNamingPolicy.CamelCase.ConvertName(rejection.ToString()) : null,
                LastReceipt.TryGetProperty("reason", out var value) ? value.GetString() : null);
            Assert.Equal(expected,
                LastReceipt.TryGetProperty("expectedReplyToStep", out var actual) ? actual.GetInt32() : null);
        }

        public async Task Redirect(Uri target)
        {
            var root = await Read();
            Assert.Equal("battleMoved", root.GetProperty("type").GetString());
            Assert.Equal(target.AbsoluteUri, root.GetProperty("reconnect").GetString());
        }

        public async Task ExpectClose(WebSocketCloseStatus status)
        {
            Assert.Equal(WebSocketMessageType.Close, (await socket.ReceiveAsync(buffer.AsMemory(), token)).MessageType);
            Assert.Equal(status, socket.CloseStatus);
        }

        public async Task ExpectDisconnected() =>
            await Assert.ThrowsAsync<WebSocketException>(async () => await socket.ReceiveAsync(buffer.AsMemory(), token));

        public void Dispose() => socket.Dispose();
    }

    private sealed class SendGate(Func<JsonElement, bool> predicate)
    {
        private readonly TaskCompletionSource<JsonElement> entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public void Release() => released.TrySetResult();
        private readonly TaskCompletionSource cancelled = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task<JsonElement> Entered => entered.Task;
        public Task Cancelled => cancelled.Task;

        public async ValueTask BeforeSend(ReadOnlyMemory<byte> buffer, CancellationToken token)
        {
            var message = JsonSerializer.Deserialize<JsonElement>(buffer.Span);
            if (!predicate(message))
                return;
            entered.SetResult(message);
            try
            {
                await released.Task.WaitAsync(token);
            }
            finally
            {
                cancelled.SetResult();
            }
        }
    }

    private sealed class ReceiveGate
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public Task Entered => entered.Task;
        public void Release() => released.TrySetResult();

        public Task Hold()
        {
            entered.TrySetResult();
            return released.Task;
        }
    }

    private sealed class GatedWebSocketFeature(IHttpWebSocketFeature inner, SendGate? sending, ReceiveGate? receiving) : IHttpWebSocketFeature
    {
        public bool IsWebSocketRequest => inner.IsWebSocketRequest;
        public async Task<WebSocket> AcceptAsync(WebSocketAcceptContext context) => new GatedSocket(await inner.AcceptAsync(context), sending, receiving);
    }

    private sealed class GatedSocket(WebSocket inner, SendGate? sending, ReceiveGate? receiving) : WebSocket
    {
        public override WebSocketCloseStatus? CloseStatus => inner.CloseStatus;
        public override string? CloseStatusDescription => inner.CloseStatusDescription;
        public override string? SubProtocol => inner.SubProtocol;
        public override WebSocketState State => inner.State;
        public override void Abort() => inner.Abort();
        public override void Dispose() => inner.Dispose();
        public override Task CloseAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            inner.CloseAsync(status, description, token);
        public override Task CloseOutputAsync(WebSocketCloseStatus status, string? description, CancellationToken token) =>
            inner.CloseOutputAsync(status, description, token);
        public override Task<WebSocketReceiveResult> ReceiveAsync(ArraySegment<byte> buffer, CancellationToken token) =>
            inner.ReceiveAsync(buffer, token);
        public override async ValueTask<ValueWebSocketReceiveResult> ReceiveAsync(Memory<byte> buffer, CancellationToken token)
        {
            var frame = await inner.ReceiveAsync(buffer, token);
            if (receiving is not null)
                await receiving.Hold();
            return frame;
        }
        public override Task SendAsync(ArraySegment<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token) =>
            SendAsync(buffer.AsMemory(), type, end, token).AsTask();
        public override async ValueTask SendAsync(ReadOnlyMemory<byte> buffer, WebSocketMessageType type, bool end, CancellationToken token)
        {
            if (sending is not null)
                await sending.BeforeSend(buffer, token);
            await inner.SendAsync(buffer, type, end, token);
        }
    }
}
