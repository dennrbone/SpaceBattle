using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using SpaceBattle.Core;
using SpaceBattle.Server;
using SpaceBattle.WebSockets;

namespace SpaceBattle.UnitTests;

public sealed class ResourceManagementTests
{
    private static readonly TimeSpan TestTimeout = TimeSpan.FromSeconds(10);

    [Fact]
    public async Task DefaultSixtySecondReplyTimeoutRespectsTenTicksAndPreservesRemainderAcrossWorkersAndServers()
    {
        var clock = new ControllableClock();
        var sink = new SnapshotQueue();
        using var source = new BattleScheduler(2, sink, timeProvider: clock);
        var battle = CreateBattle();
        var game = source.StartBattle(1, 1, 2, battle, workerIndex: 0);

        var initial = await sink.ReadAsync(TestTimeout);
        Assert.Equal(0, initial.Snapshot.Step);
        Assert.True(SpinWait.SpinUntil(() => source.GetWorkerLoads()[0].WaitingBattles == 1 && clock.TimerCount == 1, TestTimeout));
        Assert.Equal(10, battle.Step);
        Assert.Equal(TimeSpan.FromSeconds(60), clock.LastDelay);

        // Advance 25 seconds, move to another worker thread, verify remaining 35 seconds is preserved.
        clock.Advance(TimeSpan.FromSeconds(25));
        Assert.Null(game.EndReason);
        Assert.True(await game.MoveToAsync(1).WaitAsync(TestTimeout));
        Assert.Equal(1, source.GetWorkerLoads()[1].WaitingBattles);

        clock.Advance(TimeSpan.FromSeconds(10));
        Assert.Null(game.EndReason);

        // Freeze and serialize for cross-server migration; 25 seconds must remain.
        await game.FreezeAsync().WaitAsync(TestTimeout);
        var serialized = JsonSerializer.Serialize(game.CaptureState(), GameState.Json);
        var state = JsonSerializer.Deserialize<GameState>(serialized, GameState.Json)!;
        Assert.Equal(TimeSpan.FromSeconds(60), state.ReplyTimeout);
        Assert.Equal(TimeSpan.FromSeconds(25), state.WaitRemaining);

        // Restore on a destination scheduler with its own controllable clock.
        var destinationClock = new ControllableClock();
        var destinationSink = new SnapshotQueue();
        using var destination = new BattleScheduler(1, destinationSink, timeProvider: destinationClock);
        var restored = destination.RestoreBattle(state);
        restored.Resume();
        Assert.Equal(TimeSpan.FromSeconds(25), destinationClock.LastDelay);

        // 24 seconds elapsed on destination: battle is still waiting.
        destinationClock.Advance(TimeSpan.FromSeconds(24));
        Assert.Null(restored.EndReason);
        Assert.False(restored.Completion.IsCompleted);

        // Final 1 second expires the 60-second total deadline.
        destinationClock.Advance(TimeSpan.FromSeconds(1));
        var finalSnapshot = await restored.Completion.WaitAsync(TestTimeout);
        Assert.Equal(BattleEndReason.ReplyTimeout, restored.EndReason);
        Assert.Equal(10, finalSnapshot.Step);
        Assert.Equal(0, destinationClock.TimerCount);

        source.Relinquish(1, game);
    }

    [Fact]
    public async Task DefaultSixtySecondTimeoutExpiresWithoutTransferUsingControllableClock()
    {
        var clock = new ControllableClock();
        var sink = new SnapshotQueue();
        using var scheduler = new BattleScheduler(1, sink, timeProvider: clock);
        var game = scheduler.StartBattle(1, 1, 2, CreateBattle());

        await sink.ReadAsync(TestTimeout);
        Assert.True(SpinWait.SpinUntil(() => scheduler.GetWorkerLoads()[0].WaitingBattles == 1 && clock.TimerCount == 1, TestTimeout));

        clock.Advance(TimeSpan.FromSeconds(59));
        Assert.Null(game.EndReason);
        Assert.False(game.Completion.IsCompleted);

        clock.Advance(TimeSpan.FromSeconds(1));
        var completed = await game.Completion.WaitAsync(TestTimeout);
        Assert.Equal(BattleEndReason.ReplyTimeout, game.EndReason);
        Assert.Equal(10, completed.Step);
    }

    [Fact]
    public async Task WebSocketConnectionLimitRejectsWith429AndAllowsReconnectReplacementAtFullLimit()
    {
        var server = new SpaceBattleServer();
        var alice = server.Login(server.RegisterPlayer("alice", "pw").Login, "pw");
        var bob = server.Login(server.RegisterPlayer("bob", "pw").Login, "pw");
        var snapshots = new BattleAgentSnapshots(outgoingCapacity: 4, maxConnectionsPerPlayer: 2);
        Assert.Equal(2, snapshots.MaxConnectionsPerPlayer);
        Assert.Throws<ArgumentOutOfRangeException>(() => new BattleAgentSnapshots(4, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BattleAgentSnapshots(4, -1));

        using var scheduler = new BattleScheduler(2, snapshots, Timeout.InfiniteTimeSpan, TimeProvider.System);
        scheduler.StartBattle(1, alice.PlayerId, bob.PlayerId, CreateBattle());
        scheduler.StartBattle(2, alice.PlayerId, bob.PlayerId, CreateBattle());
        scheduler.StartBattle(3, alice.PlayerId, bob.PlayerId, CreateBattle());

        var builder = WebApplication.CreateSlimBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseKestrel(options => options.Listen(IPAddress.Loopback, 0));
        await using var app = builder.Build();
        app.UseWebSockets();
        app.MapBattleAgents(server, scheduler, snapshots);
        await app.StartAsync();

        var origin = new Uri(app.Urls.Single());
        using var timeout = new CancellationTokenSource(TestTimeout);
        var token = timeout.Token;

        var a1 = await ConnectWebSocketAsync(origin, 1, alice.Token, token);
        var a2 = await ConnectWebSocketAsync(origin, 2, alice.Token, token);
        try
        {
            Assert.Equal(2, snapshots.GetPlayerConnectionCount(alice.PlayerId));

            // Third simultaneous battle for alice must fail before upgrade with HTTP 429.
            await ExpectUpgradeStatusAsync(origin, 3, alice.Token, HttpStatusCode.TooManyRequests, token);
            Assert.Equal(2, snapshots.GetPlayerConnectionCount(alice.PlayerId));

            // Bob has an independent per-player quota and can still connect.
            using var b1 = await ConnectWebSocketAsync(origin, 1, bob.Token, token);
            Assert.Equal(1, snapshots.GetPlayerConnectionCount(bob.PlayerId));

            // Reconnecting alice to battle 1 at full limit replaces the old socket without exceeding limit.
            using var a1Replacement = await ConnectWebSocketAsync(origin, 1, alice.Token, token);
            await ReceiveSnapshotAsync(a1Replacement, token);
            Assert.Equal(2, snapshots.GetPlayerConnectionCount(alice.PlayerId));

            // The superseded socket must close; limit is still 2 so battle 3 is still rejected.
            await ExpectClosedOrAbortedAsync(a1, token);
            await ExpectUpgradeStatusAsync(origin, 3, alice.Token, HttpStatusCode.TooManyRequests, token);

            // Closing battle 2 frees a slot so alice can now connect to battle 3.
            await a2.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", token);
            Assert.True(SpinWait.SpinUntil(() => snapshots.GetPlayerConnectionCount(alice.PlayerId) == 1, TestTimeout));

            using var a3 = await ConnectWebSocketAsync(origin, 3, alice.Token, token);
            await ReceiveSnapshotAsync(a3, token);
            Assert.Equal(2, snapshots.GetPlayerConnectionCount(alice.PlayerId));

            await a1Replacement.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
            await a3.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
            await b1.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", token);
        }
        finally
        {
            a1.Dispose();
            a2.Dispose();
        }

        Assert.True(SpinWait.SpinUntil(() => snapshots.GetPlayerConnectionCount(alice.PlayerId) == 0
            && snapshots.GetPlayerConnectionCount(bob.PlayerId) == 0, TestTimeout));
        await app.StopAsync(token);
    }

    [Fact]
    public void SessionExpirationLimitCleanupAndRevocationInSpaceBattleServer()
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpaceBattleServer(sessionLifetime: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpaceBattleServer(sessionLifetime: TimeSpan.FromSeconds(-1)));
        Assert.Throws<ArgumentOutOfRangeException>(() => new SpaceBattleServer(maxSessionsPerPlayer: 0));

        var clock = new ControllableClock();
        var server = new SpaceBattleServer(
            timeProvider: clock,
            sessionLifetime: TimeSpan.FromMinutes(10),
            maxSessionsPerPlayer: 2);
        server.RegisterRuleSet(new RuleSet("std", "Standard", (_, _) => new BattleConfig()));
        var alice = server.RegisterPlayer("alice", "pw");
        var bob = server.RegisterPlayer("bob", "pw");

        // t = 0: alice logs in -> s1 (expires t=10)
        var s1 = server.Login("alice", "pw");
        Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(10), s1.ExpiresAt);
        Assert.Equal(1, server.ActiveSessionCount);
        server.SelectRules(s1, ["std"]);

        // t = 2: alice logs in -> s2 (expires t=12)
        clock.Advance(TimeSpan.FromMinutes(2));
        var s2 = server.Login("alice", "pw");
        Assert.Equal(2, server.ActiveSessionCount);

        // t = 4: alice logs in -> s3 (expires t=14), oldest s1 evicted by per-player limit
        clock.Advance(TimeSpan.FromMinutes(2));
        var s3 = server.Login("alice", "pw");
        Assert.Equal(2, server.ActiveSessionCount);
        Assert.Null(server.FindSession(s1.Token));
        Assert.Throws<UnauthorizedAccessException>(() => server.SelectRules(s1, ["std"]));
        Assert.Equal(s2, server.FindSession(s2.Token));
        Assert.Equal(s3, server.FindSession(s3.Token));

        // Bob has his own independent session limit.
        var bobSession = server.Login("bob", "pw");
        Assert.Equal(3, server.ActiveSessionCount);

        // t = 12: s2 expired (t=12), s3 (t=14) and bobSession (t=14) are still active.
        // Logging alice in cleans expired s2 first, so s3 is preserved!
        clock.Advance(TimeSpan.FromMinutes(8));
        var s4 = server.Login("alice", "pw");
        Assert.Null(server.FindSession(s2.Token));
        Assert.Equal(s3, server.FindSession(s3.Token));
        Assert.Equal(s4, server.FindSession(s4.Token));
        Assert.Equal(3, server.ActiveSessionCount);

        // Revocation checks: null, mismatched playerId, valid session, repeated revocation.
        Assert.Throws<ArgumentNullException>(() => server.RevokeSession((AuthSession)null!));
        Assert.False(server.RevokeSession(new AuthSession(s3.Token, bob.PlayerId, "bob")));
        Assert.NotNull(server.FindSession(s3.Token));
        Assert.True(server.RevokeSession(s3));
        Assert.False(server.RevokeSession(s3));
        Assert.False(server.RevokeSession(s3.Token));
        Assert.Null(server.FindSession(s3.Token));
        Assert.Throws<UnauthorizedAccessException>(() => server.SelectRules(s3, ["std"]));

        // Revoke by token works and removes bob's player bucket when empty.
        Assert.True(server.RevokeSession(bobSession.Token));
        Assert.Null(server.FindSession(bobSession.Token));
        Assert.Equal(1, server.ActiveSessionCount);

        // Verify limit = 1 replaces the single session cleanly.
        var singleLimitServer = new SpaceBattleServer(timeProvider: clock, maxSessionsPerPlayer: 1);
        singleLimitServer.RegisterPlayer("solo", "pw");
        var first = singleLimitServer.Login("solo", "pw");
        var second = singleLimitServer.Login("solo", "pw");
        Assert.Null(singleLimitServer.FindSession(first.Token));
        Assert.Equal(second, singleLimitServer.FindSession(second.Token));
        Assert.Equal(1, singleLimitServer.ActiveSessionCount);

        // Advance past s4 expiration (t=22) and verify PruneExpiredSessions frees memory.
        clock.Advance(TimeSpan.FromMinutes(10));
        Assert.Equal(1, server.PruneExpiredSessions());
        Assert.Equal(0, server.PruneExpiredSessions());
        Assert.Equal(0, server.ActiveSessionCount);
        Assert.Throws<UnauthorizedAccessException>(() => server.SelectRules(s4, ["std"]));
    }

    [Fact]
    public async Task ServerConfiguresDefaultTimeoutKestrelLimitsSessionExpiryRevocationAndPerPlayerWebSockets()
    {
        var clock = new ControllableClock();
        var alicePassword = Guid.NewGuid().ToString();
        var bobPassword = Guid.NewGuid().ToString();
        using var timeout = new CancellationTokenSource(TestTimeout);
        var token = timeout.Token;

        // Invalid Kestrel and reply timeout settings are rejected.
        Assert.Throws<ArgumentOutOfRangeException>(() => Program.Build([
            "--BattleServer:ReplyTimeoutMs=0", $"--BattleServer:AlicePassword={alicePassword}", $"--BattleServer:BobPassword={bobPassword}"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Program.Build([
            "--BattleServer:MaxConcurrentConnections=0", $"--BattleServer:AlicePassword={alicePassword}", $"--BattleServer:BobPassword={bobPassword}"]));
        Assert.Throws<ArgumentOutOfRangeException>(() => Program.Build([
            "--BattleServer:MaxConcurrentUpgradedConnections=0", $"--BattleServer:AlicePassword={alicePassword}", $"--BattleServer:BobPassword={bobPassword}"]));

        // Explicit ReplyTimeoutMs=-1 keeps infinite waiting available.
        var infiniteClock = new ControllableClock();
        await using (var infiniteApp = Program.Build([
            "--BattleServer:Port=0", "--BattleServer:ReplyTimeoutMs=-1",
            $"--BattleServer:AlicePassword={alicePassword}", $"--BattleServer:BobPassword={bobPassword}"],
            timeProvider: infiniteClock))
        {
            var infiniteLimits = infiniteApp.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;
            Assert.Equal(Program.DefaultMaxConcurrentConnections, infiniteLimits.MaxConcurrentConnections);
            Assert.Equal(Program.DefaultMaxConcurrentConnections, infiniteLimits.MaxConcurrentUpgradedConnections);
            var infiniteScheduler = infiniteApp.Services.GetRequiredService<BattleScheduler>();
            Assert.True(SpinWait.SpinUntil(() => infiniteScheduler.GetWorkerLoads().Sum(w => w.WaitingBattles) == 1, TestTimeout));
            Assert.Equal(0, infiniteClock.TimerCount);
        }

        // Main server with default 60s reply timeout, custom Kestrel limits, 5m session TTL, 1 connection/player.
        await using var app = Program.Build([
            "--BattleServer:Address=127.0.0.1", "--BattleServer:Port=0", "--BattleServer:Workers=2",
            "--BattleServer:MaxConcurrentConnections=64", "--BattleServer:MaxConcurrentUpgradedConnections=16",
            "--BattleServer:MaxConnectionsPerPlayer=1",
            "--BattleServer:SessionLifetimeMs=300000", "--BattleServer:MaxSessionsPerPlayer=2",
            "--BattleServer:ClosedBattleRetentionMs=60000", "--BattleServer:MaxClosedBattles=4",
            $"--BattleServer:AlicePassword={alicePassword}", $"--BattleServer:BobPassword={bobPassword}"],
            timeProvider: clock);

        var limits = app.Services.GetRequiredService<IOptions<KestrelServerOptions>>().Value.Limits;
        Assert.Equal(64, limits.MaxConcurrentConnections);
        Assert.Equal(16, limits.MaxConcurrentUpgradedConnections);

        var scheduler = app.Services.GetRequiredService<BattleScheduler>();
        scheduler.StartBattle(2, 1, 2, CreateBattle());

        await app.StartAsync(token);
        try
        {
            var origin = new Uri(app.Urls.Single());
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = origin };

            // Unauthorized DELETE /sessions cases.
            using (var missing = await http.DeleteAsync("/sessions", token))
                Assert.Equal(HttpStatusCode.Unauthorized, missing.StatusCode);
            using (var wrongScheme = new HttpRequestMessage(HttpMethod.Delete, "/sessions"))
            {
                wrongScheme.Headers.Authorization = new AuthenticationHeaderValue("Basic", "abc");
                using var response = await http.SendAsync(wrongScheme, token);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
            using (var badGuid = new HttpRequestMessage(HttpMethod.Delete, "/sessions"))
            {
                badGuid.Headers.Authorization = new AuthenticationHeaderValue("Bearer", "not-a-guid");
                using var response = await http.SendAsync(badGuid, token);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
            using (var unknown = new HttpRequestMessage(HttpMethod.Delete, "/sessions"))
            {
                unknown.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Guid.NewGuid().ToString());
                using var response = await http.SendAsync(unknown, token);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }

            // Login and revoke via DELETE /sessions -> 204, then rejected with 401 on DELETE and WebSocket.
            var revoked = await LoginAsync(http, "alice", alicePassword, token);
            Assert.Equal(clock.GetUtcNow() + TimeSpan.FromMinutes(5), revoked.ExpiresAt);
            using (var delete = new HttpRequestMessage(HttpMethod.Delete, "/sessions"))
            {
                delete.Headers.Authorization = new AuthenticationHeaderValue("Bearer", revoked.Token.ToString());
                using var response = await http.SendAsync(delete, token);
                Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
            }
            using (var deleteAgain = new HttpRequestMessage(HttpMethod.Delete, "/sessions"))
            {
                deleteAgain.Headers.Authorization = new AuthenticationHeaderValue("Bearer", revoked.Token.ToString());
                using var response = await http.SendAsync(deleteAgain, token);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
            await ExpectUpgradeStatusAsync(origin, 1, revoked.Token, HttpStatusCode.Unauthorized, token);

            // Connect with active session to battle 1; second battle hits MaxConnectionsPerPlayer=1 -> HTTP 429.
            var active = await LoginAsync(http, "alice", alicePassword, token);
            using (var ws = await ConnectWebSocketAsync(origin, 1, active.Token, token))
            {
                await ReceiveSnapshotAsync(ws, token);
                await ExpectUpgradeStatusAsync(origin, 2, active.Token, HttpStatusCode.TooManyRequests, token);
                await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, "bye", token);
            }

            // Default 60s reply timeout expires both demo battle 1 and battle 2 when clock advances 60s.
            Assert.True(SpinWait.SpinUntil(() => scheduler.GetWorkerLoads().Sum(w => w.WaitingBattles) == 2, TestTimeout));
            clock.Advance(TimeSpan.FromSeconds(60));
            Assert.True(SpinWait.SpinUntil(() => scheduler.ClosedBattleCount == 2, TestTimeout));

            // Advance past session lifetime (remaining 4 minutes -> total 5 minutes): expired token rejected with 401.
            clock.Advance(TimeSpan.FromMinutes(4));
            await ExpectUpgradeStatusAsync(origin, 1, active.Token, HttpStatusCode.Unauthorized, token);
            using (var deleteExpired = new HttpRequestMessage(HttpMethod.Delete, "/sessions"))
            {
                deleteExpired.Headers.Authorization = new AuthenticationHeaderValue("Bearer", active.Token.ToString());
                using var response = await http.SendAsync(deleteExpired, token);
                Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
            }
        }
        finally
        {
            await app.StopAsync(token);
        }
    }

    [Fact]
    public async Task ClosedBattleCleanupByTimeAndCountPreservesActiveAndMigratingBattlesAndPreventsOldMessageReplay()
    {
        var clock = new ControllableClock();
        var sink = new SnapshotQueue();
        Assert.Throws<ArgumentOutOfRangeException>(() => new BattleScheduler(1, sink, TimeSpan.FromSeconds(60), clock,
            closedBattleRetention: TimeSpan.Zero));
        Assert.Throws<ArgumentOutOfRangeException>(() => new BattleScheduler(1, sink, TimeSpan.FromSeconds(60), clock,
            maxClosedBattles: 0));

        using var scheduler = new BattleScheduler(
            workerCount: 2,
            snapshots: sink,
            replyTimeout: Timeout.InfiniteTimeSpan,
            timeProvider: clock,
            closedBattleRetention: TimeSpan.FromSeconds(30),
            maxClosedBattles: 2);

        // Start an active battle (100) and a transferring/migrating battle (101).
        var activeBattle = CreateBattle();
        var activeGame = scheduler.StartBattle(100, 1, 2, activeBattle, workerIndex: 0);
        var activeMsg = Guid.NewGuid();
        Assert.True(SpinWait.SpinUntil(() => scheduler.Receiver.GetOpenRequest(100, 1) is not null, TestTimeout));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(100, 1, 0, activeMsg, [BattleOrder.Move(1, 10)]));

        var migratingBattle = CreateBattle();
        var migratingGame = scheduler.StartBattle(101, 1, 2, migratingBattle, workerIndex: 0);
        var migratingMsg = Guid.NewGuid();
        Assert.True(SpinWait.SpinUntil(() => scheduler.Receiver.GetOpenRequest(101, 1) is not null, TestTimeout));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(101, 1, 0, migratingMsg, [BattleOrder.Move(1, 10)]));
        await migratingGame.FreezeAsync().WaitAsync(TestTimeout);

        // Start a battle with a thread transfer in flight (102) by holding a worker tick gate.
        var transferringBattle = new Battle(new BattleConfig
        {
            Width = 20,
            Height = 20,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(19, 19), 0)],
            InitialShips =
            [
                new(10, 1, new(1, 1), 0, Speed: 1, Fuel: 10, Rockets: 3),
                new(20, 2, new(15, 15), Math.PI, Speed: 1, Fuel: 10, Rockets: 3)
            ]
        });
        var holdTick = new TickGate(transferringBattle, 1);
        var transferringGame = scheduler.StartBattle(102, 1, 2, transferringBattle, workerIndex: 0);
        await holdTick.Entered.WaitAsync(TestTimeout);
        var transferTask = transferringGame.MoveToAsync(1);
        Assert.False(transferTask.IsCompleted);

        try
        {
            // Finish battles 1, 2, 3 on worker 1 to exercise count-based eviction (limit = 2).
            var (b1, m1) = await FinishBattleWithOrderAsync(scheduler, 1, workerIndex: 1);
            var (b2, m2) = await FinishBattleWithOrderAsync(scheduler, 2, workerIndex: 1);
            Assert.Equal(2, scheduler.ClosedBattleCount);
            Assert.Equal(0, scheduler.PruneClosedBattles());

            // Within retention window and count limit: duplicate confirmation works as before.
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, m1, [BattleOrder.Move(1, 10)]));
            Assert.Equal(ReplyReceipt.MessageIdConflict, scheduler.Receiver.Receive(1, 1, 0, m1, []));
            Assert.Equal(ReplyReceipt.BattleClosed, scheduler.Receiver.Receive(1, 1, 0, Guid.NewGuid(), []));
            Assert.NotNull(scheduler.Receiver.GetBattleFinished(1, 1));

            // Finishing battle 3 evicts oldest closed battle 1 by count limit.
            var (_, m3) = await FinishBattleWithOrderAsync(scheduler, 3, workerIndex: 1);
            Assert.Equal(2, scheduler.ClosedBattleCount);

            // Evicted battle 1 rejects old MessageId without re-executing anything and cannot be restarted with StartBattle.
            var b1EventsBefore = b1.Events.Count;
            Assert.Equal(ReplyReceipt.UnknownBattle, scheduler.Receiver.Receive(1, 1, 0, m1, [BattleOrder.Move(1, 10)]));
            Assert.Null(scheduler.Receiver.GetBattleFinished(1, 1));
            Assert.Equal(b1EventsBefore, b1.Events.Count);
            Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(1, 1, 2, CreateBattle()));

            // Battles 2 and 3 are still inside retention window.
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 1, 0, m2, [BattleOrder.Move(1, 10)]));
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(3, 1, 0, m3, [BattleOrder.Move(1, 10)]));

            // Advance 20 seconds and finish battle 4 (evicting battle 2 by count; battle 3 closed at t=0, battle 4 at t=20).
            clock.Advance(TimeSpan.FromSeconds(20));
            var (_, m4) = await FinishBattleWithOrderAsync(scheduler, 4, workerIndex: 1);
            Assert.Equal(2, scheduler.ClosedBattleCount);
            Assert.Equal(ReplyReceipt.UnknownBattle, scheduler.Receiver.Receive(2, 1, 0, m2, [BattleOrder.Move(1, 10)]));

            // Advance 10 seconds (t=30): battle 3 reached retention (30s), battle 4 has 20s left.
            clock.Advance(TimeSpan.FromSeconds(10));
            Assert.Equal(1, scheduler.PruneClosedBattles());
            Assert.Equal(1, scheduler.ClosedBattleCount);
            Assert.Equal(ReplyReceipt.UnknownBattle, scheduler.Receiver.Receive(3, 1, 0, m3, [BattleOrder.Move(1, 10)]));
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(4, 1, 0, m4, [BattleOrder.Move(1, 10)]));

            // Advance 20 more seconds (t=50): battle 4 expires lazily on Receiver lookup without explicit PruneClosedBattles!
            clock.Advance(TimeSpan.FromSeconds(20));
            Assert.Equal(ReplyReceipt.UnknownBattle, scheduler.Receiver.Receive(4, 1, 0, m4, [BattleOrder.Move(1, 10)]));
            Assert.Equal(0, scheduler.ClosedBattleCount);
            Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(4, 1, 2, CreateBattle()));

            // Active battle 100, frozen migrating battle 101, and transferring battle 102 were NOT touched!
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(100, 1, 0, activeMsg, [BattleOrder.Move(1, 10)]));
            Assert.False(activeGame.Completion.IsCompleted);
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(101, 1, 0, migratingMsg, [BattleOrder.Move(1, 10)]));
            Assert.False(migratingGame.Completion.IsCompleted);
        }
        finally
        {
            holdTick.Release();
        }

        Assert.True(await transferTask.WaitAsync(TestTimeout));
        Assert.False(transferringGame.Completion.IsCompleted);

        // Relinquishing a closed managed battle cleans its closed-history entry and still allows RestoreBattle (round-trip migration),
        // while StartBattle with that finished battleId remains forbidden.
        var finishedState = GameState.Create(50, 1, 2, CreateEndedBattle(), 2);
        var restoredFinished = scheduler.RestoreBattle(finishedState);
        restoredFinished.Resume();
        await restoredFinished.Completion.WaitAsync(TestTimeout);
        Assert.Equal(1, scheduler.ClosedBattleCount);
        await restoredFinished.FreezeAsync().WaitAsync(TestTimeout);
        var capturedFinished = restoredFinished.CaptureState();
        scheduler.Relinquish(50, restoredFinished);
        Assert.Equal(0, scheduler.ClosedBattleCount);
        Assert.Throws<InvalidOperationException>(() => scheduler.StartBattle(50, 1, 2, CreateBattle()));
        var restoredFinishedAgain = scheduler.RestoreBattle(capturedFinished);
        restoredFinishedAgain.Resume();
        await restoredFinishedAgain.Completion.WaitAsync(TestTimeout);

        // Relinquishing an active migrating battle allows restoring the same battleId back onto this scheduler.
        var capturedMigrating = migratingGame.CaptureState();
        scheduler.Relinquish(101, migratingGame);
        var returnedMigrating = scheduler.RestoreBattle(capturedMigrating);
        returnedMigrating.Resume();
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(101, 1, 0, migratingMsg, [BattleOrder.Move(1, 10)]));
        await returnedMigrating.StopAsync().WaitAsync(TestTimeout);

        await activeGame.StopAsync().WaitAsync(TestTimeout);
        await transferringGame.StopAsync().WaitAsync(TestTimeout);
    }

    [Fact]
    public void SingleThreadedBattleWrapsProcessNextCommandExecuteNextCommandAndAdvanceStepInScope()
    {
        BattleScope? observedInCommand = null;
        BattleScope? observedInDirectCommand = null;
        BattleScope? observedInCollision = null;
        BattleScope? observedInOrderEvent = null;

        var config = new BattleConfig
        {
            Width = 10,
            Height = 10,
            ShipCollisionRuleKey = "Collisions.Ship.Probe",
            CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>(StringComparer.Ordinal)
            {
                ["Collisions.Ship.Probe"] = _ => new ActionCommand(() => observedInCollision = BattleScope.Current)
            },
            InitialShips =
            [
                new(10, 1, new(1, 1), 0, Speed: 1, Fuel: 10),
                new(20, 2, new(2, 1), Math.PI, Speed: 1, Fuel: 10)
            ]
        };

        var outer = new Battle(new BattleConfig()).Scope;
        var battle = new Battle(config, scope =>
        {
            scope.Register("Commands.Probe", (_, _) => new ActionCommand(() => observedInDirectCommand = BattleScope.Current));
            scope.Register("IMovingObject.Velocity", (_, _) =>
            {
                observedInCommand = BattleScope.Current;
                return new Vector2D(1, 0);
            });
        });
        battle.EventRecorded += evt =>
        {
            if (evt.Kind == BattleEventKind.ShipPositionChanged)
                observedInOrderEvent = BattleScope.Current;
        };

        Assert.Null(BattleScope.Current);

        // ProcessNextCommand sets BattleScope.Current to battle.Scope and restores null.
        battle.Submit(BattleOrder.Move(1, 10));
        var outcome = battle.ProcessNextCommand();
        Assert.NotNull(outcome);
        Assert.Equal(OrderResult.Executed, outcome.Value.Result);
        Assert.Same(battle.Scope, observedInCommand);
        Assert.Same(battle.Scope, observedInOrderEvent);
        Assert.Null(BattleScope.Current);

        // AdvanceStep sets BattleScope.Current to battle.Scope (ship 10 moved to (2,1) colliding with ship 20) and restores null.
        battle.AdvanceStep();
        Assert.Same(battle.Scope, observedInCollision);
        Assert.Null(BattleScope.Current);

        // ExecuteNextCommand sets BattleScope.Current and restores an existing outer scope on success and exception.
        outer.Resolve<ICommand>("Scopes.Current.Set", outer).Execute();
        try
        {
            var probe = battle.Scope.Resolve<ICommand>("Commands.Probe");
            battle.Submit(probe);
            Assert.Throws<InvalidOperationException>(() => battle.ProcessNextCommand());
            Assert.Same(outer, BattleScope.Current);

            Assert.True(battle.ExecuteNextCommand());
            Assert.Same(battle.Scope, observedInDirectCommand);
            Assert.Same(outer, BattleScope.Current);

            observedInCollision = null;
            battle.AdvanceStep();
            Assert.Same(battle.Scope, observedInCollision);
            Assert.Same(outer, BattleScope.Current);
        }
        finally
        {
            outer.Resolve<ICommand>("Scopes.Current.Set", (object?)null).Execute();
        }
        Assert.Null(BattleScope.Current);
    }

    private static Battle CreateBattle() => new(new BattleConfig
    {
        Width = 20,
        Height = 20,
        InitialShips =
        [
            new(10, 1, new(1, 1), 0, Speed: 1, Fuel: 10, Rockets: 3),
            new(20, 2, new(15, 15), Math.PI, Speed: 1, Fuel: 10, Rockets: 3)
        ]
    });

    private static Battle CreateEndedBattle()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            InitialShips =
            [
                new(10, 1, new(2, 2), 0, Fuel: 5),
                new(20, 2, new(2, 2), Math.PI, Fuel: 5)
            ]
        });
        battle.AdvanceStep();
        return battle;
    }

    private static async Task<(Battle Battle, Guid MessageId)> FinishBattleWithOrderAsync(
        BattleScheduler scheduler, int battleId, int workerIndex)
    {
        var battle = CreateBattle();
        var game = scheduler.StartBattle(battleId, 1, 2, battle, workerIndex);
        Assert.True(SpinWait.SpinUntil(() => scheduler.Receiver.GetOpenRequest(battleId, 1) is not null, TestTimeout));
        var messageId = Guid.NewGuid();
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(battleId, 1, 0, messageId, [BattleOrder.Move(1, 10)]));
        await game.StopAsync().WaitAsync(TestTimeout);
        return (battle, messageId);
    }

    private static async Task<AuthSession> LoginAsync(HttpClient http, string login, string password, CancellationToken token)
    {
        using var response = await http.PostAsJsonAsync("/sessions", new { login, password }, token);
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<AuthSession>(token))!;
    }

    private static async Task<ClientWebSocket> ConnectWebSocketAsync(Uri origin, int battleId, Guid bearerToken, CancellationToken token)
    {
        var socket = new ClientWebSocket();
        try
        {
            socket.Options.Proxy = null;
            socket.Options.SetRequestHeader("Authorization", $"Bearer {bearerToken}");
            var uri = new UriBuilder(origin) { Scheme = "ws", Path = $"/ws/battles/{battleId}" }.Uri;
            await socket.ConnectAsync(uri, token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task ExpectUpgradeStatusAsync(Uri origin, int battleId, Guid bearerToken,
        HttpStatusCode expected, CancellationToken token)
    {
        using var socket = new ClientWebSocket();
        socket.Options.Proxy = null;
        socket.Options.CollectHttpResponseDetails = true;
        socket.Options.SetRequestHeader("Authorization", $"Bearer {bearerToken}");
        var uri = new UriBuilder(origin) { Scheme = "ws", Path = $"/ws/battles/{battleId}" }.Uri;
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(uri, token));
        Assert.Equal(expected, socket.HttpStatusCode);
    }

    private static async Task ReceiveSnapshotAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        var frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
        Assert.True(frame.EndOfMessage);
        using var json = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
        Assert.Equal("battleSnapshot", json.RootElement.GetProperty("type").GetString());
    }

    private static async Task ExpectClosedOrAbortedAsync(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        try
        {
            while (true)
            {
                var frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
                if (frame.MessageType == WebSocketMessageType.Close)
                    return;
            }
        }
        catch (WebSocketException)
        {
        }
    }

    private sealed class SnapshotQueue : IBattleSnapshotSink
    {
        private readonly Channel<BattleSnapshotRequest> channel = Channel.CreateUnbounded<BattleSnapshotRequest>();

        public void Enqueue(BattleSnapshotRequest request) => channel.Writer.TryWrite(request);

        public async Task<BattleSnapshotRequest> ReadAsync(TimeSpan timeout)
        {
            using var cts = new CancellationTokenSource(timeout);
            return await channel.Reader.ReadAsync(cts.Token);
        }
    }

    private sealed class TickGate
    {
        private readonly TaskCompletionSource entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly ManualResetEventSlim release = new(false);

        public TickGate(Battle battle, int step)
        {
            battle.EventRecorded += _ =>
            {
                if (battle.Step == step && entered.TrySetResult())
                    release.Wait();
            };
        }

        public Task Entered => entered.Task;

        public void Release() => release.Set();
    }

    private sealed class ControllableClock : TimeProvider
    {
        private readonly object gate = new();
        private readonly List<ManualTimer> timers = [];
        private DateTimeOffset utcNow = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        private long ticks;
        private TimeSpan? lastDelay;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override DateTimeOffset GetUtcNow()
        {
            lock (gate)
                return utcNow;
        }

        public override long GetTimestamp()
        {
            lock (gate)
                return ticks;
        }

        public int TimerCount
        {
            get
            {
                lock (gate)
                    return timers.Count;
            }
        }

        public TimeSpan? LastDelay
        {
            get
            {
                lock (gate)
                    return lastDelay;
            }
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            lock (gate)
            {
                lastDelay = dueTime;
                var timer = new ManualTimer(this, callback, state);
                timers.Add(timer);
                timer.Change(dueTime, period);
                return timer;
            }
        }

        public void Advance(TimeSpan by)
        {
            ManualTimer[] ready;
            lock (gate)
            {
                utcNow += by;
                ticks += by.Ticks;
                ready = timers.Where(timer => timer.Due <= ticks).ToArray();
                foreach (var timer in ready)
                    timer.Due = long.MaxValue;
            }

            foreach (var timer in ready)
                timer.Callback(timer.State);
        }

        private sealed class ManualTimer(ControllableClock clock, TimerCallback callback, object? state) : ITimer
        {
            public long Due { get; set; }
            public TimerCallback Callback { get; } = callback;
            public object? State { get; } = state;

            public bool Change(TimeSpan dueTime, TimeSpan period)
            {
                lock (clock.gate)
                    Due = clock.ticks + dueTime.Ticks;
                return true;
            }

            public void Dispose()
            {
                lock (clock.gate)
                    clock.timers.Remove(this);
            }

            public ValueTask DisposeAsync()
            {
                Dispose();
                return ValueTask.CompletedTask;
            }
        }
    }
}
