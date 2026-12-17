using System.Net;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpaceBattle.Core;
using SpaceBattle.WebSockets;
using Xunit.Abstractions;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleAgentEndpointTests : IAsyncLifetime
{
    private readonly ITestOutputHelper output;
    private readonly TestRuntime runtime = new();
    private readonly SpaceBattleServer server;
    private readonly StubReceiver receiver = new();
    private readonly TaskCompletionSource connectionEnded = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(15));
    private readonly WebApplication app;
    private readonly AuthSession alice, bob, outsider;
    private readonly int battleId;
    private Uri Address => new(app.Urls.Single().Replace("http://", "ws://") + $"/ws/battles/{battleId}");
    private CancellationToken Token => timeout.Token;

    public BattleAgentEndpointTests(ITestOutputHelper output)
    {
        this.output = output;
        server = new SpaceBattleServer(runtime);
        server.RegisterRuleSet(new RuleSet("duel", "Duel", (a, b) => new BattleConfig
        {
            InitialShips =
            [
                new(10, a, new(1, 1), 0, 5, 1),
                new(20, b, new(4, 1), Math.PI, 5, 1)
            ]
        }));
        alice = Login("alice");
        bob = Login("bob");
        outsider = Login("outsider");
        foreach (var player in new[] { alice, bob })
        {
            server.UploadProgram(player, "test", "idle");
            server.SelectRules(player, ["duel"]);
            server.ActivateParticipation(player);
        }
        battleId = server.RunMatchmaking().Battle!.BattleId;
        server.StartBattle(battleId);

        var builder = WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        app = builder.Build();
        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            try { await next(context); }
            finally { connectionEnded.TrySetResult(); }
        });
        app.MapBattleAgents(server, receiver);
    }

    private AuthSession Login(string login) => server.Login(server.RegisterPlayer(login, "pw").Login, "pw");
    public Task InitializeAsync() => app.StartAsync(Token);

    public async Task DisposeAsync()
    {
        await app.StopAsync(Token);
        await app.DisposeAsync();
        timeout.Dispose();
    }

    [Fact]
    public async Task ForwardsWholePacketsWithSessionIdentitiesIncludingEmptyOrders()
    {
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        var initial = await ReadSnapshot(a, 0);
        Assert.Equal((10, 10, 2), (initial.Width, initial.Height, initial.Ships.Count));
        Assert.Equal(initial.Ships, (await ReadSnapshot(b, 0)).Ships);

        var id = Guid.NewGuid();
        var packet = JsonSerializer.SerializeToUtf8Bytes(new
        {
            BattleId = battleId, ReplyToStep = 0, MessageId = id, PlayerId = bob.PlayerId,
            Orders = new[] { new { ShipId = 10, Kind = "Move", PlayerId = bob.PlayerId },
                             new { ShipId = 20, Kind = "Move", PlayerId = bob.PlayerId } }
        });
        await a.SendAsync(packet.AsMemory(0, 9), WebSocketMessageType.Text, false, Token);
        await a.SendAsync(packet.AsMemory(9), WebSocketMessageType.Text, true, Token);
        var first = await receiver.Next(Token);
        Assert.Equal((battleId, alice.PlayerId, 0, id),
            (first.BattleId, first.PlayerId, first.ReplyToStep, first.MessageId));
        Assert.Equal([BattleOrder.Move(alice.PlayerId, 10), BattleOrder.Move(alice.PlayerId, 20)], first.Orders);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(a, first, "Accepted");

        await Reply(b, 0, id, []);
        var second = await receiver.Next(Token);
        Assert.Equal(bob.PlayerId, second.PlayerId);
        Assert.Empty(second.Orders);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(b, second, "Accepted");

        // Only a simulation tick advances the battle.
        Assert.Equal(1, server.ExecuteBattleTurn(battleId).Step);
        Assert.Equal(initial.Ships, (await ReadSnapshot(a, 1)).Ships);
        await ReadSnapshot(b, 1);
        runtime.Fire = true;
        server.ExecuteBattleTurn(battleId);
        await ReadSnapshot(a, 2);
        await ReadSnapshot(b, 2);
        server.ExecuteBattleTurn(battleId);
        var final = await ReadSnapshot(b, 3);
        Assert.Equal(BattleStatus.Won, final.Status);
        Assert.Equal(alice.PlayerId, (await ReadSnapshot(a, 3)).WinnerPlayerId);
        await ExpectClose(a, WebSocketCloseStatus.NormalClosure);
        await ExpectClose(b, WebSocketCloseStatus.NormalClosure);
        await a.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await b.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await Denied($"Bearer {alice.Token}", HttpStatusCode.Forbidden);
    }

    [Fact]
    public async Task RejectsInvalidSessionsAndNonParticipantsBeforeUpgrade()
    {
        using var http = new HttpClient();
        using var response = await http.GetAsync(Address.ToString().Replace("ws://", "http://"), Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        await Denied(null, HttpStatusCode.Unauthorized);
        await Denied("Basic abc", HttpStatusCode.Unauthorized);
        await Denied("Bearer unknown", HttpStatusCode.Unauthorized);
        await Denied($"Bearer {Guid.NewGuid()}", HttpStatusCode.Unauthorized);
        await Denied($"Bearer {outsider.Token}", HttpStatusCode.Forbidden);
        await Denied($"Bearer {alice.Token}", HttpStatusCode.Forbidden, new Uri(Address, "999"));
    }

    [Fact]
    public async Task RejectsMalformedAndMisroutedPacketsWithoutAdvancing()
    {
        var id = Guid.NewGuid();
        await Invalid("{", WebSocketCloseStatus.InvalidPayloadData);
        await Invalid("{}", WebSocketCloseStatus.InvalidPayloadData);
        await Invalid("null");
        await Invalid($$"""{"BattleId":1,"ReplyToStep":0,"MessageId":"{{id}}","Orders":null}""");
        await Invalid($$"""{"BattleId":1,"ReplyToStep":0,"MessageId":"{{id}}","Orders":[null]}""");
        await Invalid($$"""{"BattleId":1,"MessageId":"{{id}}","Orders":[]}""", WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"BattleId":1,"ReplyToStep":0,"MessageId":"{{id}}","Orders":[{"ShipId":10}]}""",
            WebSocketCloseStatus.InvalidPayloadData);
        await Invalid($$"""{"BattleId":2,"ReplyToStep":0,"MessageId":"{{id}}","Orders":[]}""");
        await Invalid($$"""{"BattleId":1,"ReplyToStep":0,"MessageId":"{{Guid.Empty}}","Orders":[]}""");
        await Invalid("[]", WebSocketCloseStatus.InvalidMessageType, WebSocketMessageType.Binary);
        await Invalid(new string(' ', 65536), WebSocketCloseStatus.MessageTooBig, end: false);
        Assert.False(receiver.HasPacket);
        using var socket = await Connect(alice);
        await ReadSnapshot(socket, 0);
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task RejectsInvalidUtf8WithoutLosingTheBattle()
    {
        using var socket = await Connect(alice);
        await ReadSnapshot(socket, 0);
        await socket.SendAsync(new byte[] { 0xff }, WebSocketMessageType.Text, true, Token);
        await ExpectClose(socket, WebSocketCloseStatus.InvalidPayloadData);
        using var retry = await Connect(alice);
        await ReadSnapshot(retry, 0);
        await retry.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task ForwardsReplyToSnapshot100AtTick110AndWaitsForConfirmation()
    {
        for (var i = 0; i < 100; i++)
            server.ExecuteBattleTurn(battleId);
        using var socket = await Connect(alice);
        await ReadSnapshot(socket, 100);
        for (var tick = 101; tick <= 110; tick++)
        {
            server.ExecuteBattleTurn(battleId);
            await ReadSnapshot(socket, tick);
        }

        var id = Guid.NewGuid();
        await Reply(socket, 100, id, [new { Kind = "Refuel", ShipId = 10, TankerShipId = 11, TransferAmount = 3 }]);
        var packet = await receiver.Next(Token);
        Assert.Equal((100, id), (packet.ReplyToStep, packet.MessageId));
        Assert.Equal(BattleOrder.Refuel(alice.PlayerId, 10, 11, 3), Assert.Single(packet.Orders));

        // The next frame must be a snapshot, even while the receiver is deciding.
        server.ExecuteBattleTurn(battleId);
        await ReadSnapshot(socket, 111);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(socket, packet, "Accepted");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task RetryLaterLeavesConnectionOpenAndPassesRetryToReceiver()
    {
        using var socket = await Connect(alice);
        await ReadSnapshot(socket, 0);
        var id = Guid.NewGuid();
        await Reply(socket, 0, id, []);
        var first = await receiver.Next(Token);
        receiver.Decide(ReceiptStatus.RetryLater);
        await ExpectReceipt(socket, first, "RetryLater");

        await Reply(socket, 0, id, []);
        var retry = await receiver.Next(Token);
        Assert.Equal(id, retry.MessageId);
        Assert.Equal(0, retry.ReplyToStep);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(socket, retry, "Accepted");

        await Reply(socket, 42, Guid.NewGuid(), []);
        var future = await receiver.Next(Token);
        Assert.Equal(42, future.ReplyToStep);
        receiver.Decide(ReceiptStatus.Rejected);
        await ExpectReceipt(socket, future, "Rejected");
        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task TwoAgentsRecoverFromLostConfirmationAndRetryLaterIndependently()
    {
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        var first = await ReadSnapshot(a, 0);
        Assert.Equal(first.Ships, (await ReadSnapshot(b, 0)).Ships);

        // The same message ID belongs to two independent, authenticated players.
        var id = Guid.NewGuid();
        object[] orders = [new { Kind = "RotateClockwise", ShipId = 10 }, new { Kind = "Move", ShipId = 10 }];
        await Reply(a, first.Step, id, orders);
        var packetA = await receiver.Next(Token);
        Assert.Equal((battleId, alice.PlayerId, first.Step, id),
            (packetA.BattleId, packetA.PlayerId, packetA.ReplyToStep, packetA.MessageId));
        Assert.Equal([BattleOrder.RotateClockwise(alice.PlayerId, 10), BattleOrder.Move(alice.PlayerId, 10)],
            packetA.Orders);
        receiver.Decide(ReceiptStatus.Accepted);
        Assert.Equal(ReceiptStatus.Accepted, await receiver.LastDecision.WaitAsync(Token));
        // Lose the confirmation: the client never reads it.
        a.Abort();
        await connectionEnded.Task.WaitAsync(Token);

        await Reply(b, first.Step, id, []);
        var packetB = await receiver.Next(Token);
        Assert.Equal((bob.PlayerId, id), (packetB.PlayerId, packetB.MessageId));
        Assert.Empty(packetB.Orders);
        receiver.Decide(ReceiptStatus.RetryLater);
        await ExpectReceipt(b, packetB, "RetryLater");

        server.ExecuteBattleTurn(battleId);
        var current = await ReadSnapshot(b, 1);
        using var reconnected = await Connect(alice);
        Assert.Equal(current.Ships, (await ReadSnapshot(reconnected, 1)).Ships);
        await Reply(reconnected, first.Step, id, orders);
        await ExpectReceipt(reconnected, packetA, "Accepted");
        Assert.False(receiver.HasPacket);

        await Reply(b, first.Step, id, []);
        var retry = await receiver.Next(Token);
        Assert.Equal((battleId, bob.PlayerId, first.Step, id),
            (retry.BattleId, retry.PlayerId, retry.ReplyToStep, retry.MessageId));
        Assert.Empty(retry.Orders);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(b, retry, "Accepted");
        Assert.False(receiver.HasPacket);
        server.ExecuteBattleTurn(battleId);
        await ReadSnapshot(reconnected, 2);
        await ReadSnapshot(b, 2);
        await reconnected.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await b.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task ReconnectBeforeConfirmationSharesThePendingDecisionAndReplaysIt()
    {
        var id = Guid.NewGuid();
        object[] orders = [new { Kind = "Move", ShipId = 10 }];
        using var original = await Connect(alice);
        await ReadSnapshot(original, 0);
        await Reply(original, 0, id, orders);
        var packet = await receiver.Next(Token);
        original.Abort();
        await connectionEnded.Task.WaitAsync(Token);

        server.ExecuteBattleTurn(battleId);
        using var retry = await Connect(server.Login("alice", "pw"));
        await ReadSnapshot(retry, 1);
        await Reply(retry, 0, id, orders);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(retry, packet, "Accepted");
        Assert.False(receiver.HasPacket);
        await retry.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);

        using var again = await Connect(alice);
        await ReadSnapshot(again, 1);
        await Reply(again, 0, id, orders);
        await ExpectReceipt(again, packet, "Accepted");
        Assert.False(receiver.HasPacket);
        await again.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Theory]
    [InlineData(ReceiptStatus.Rejected)]
    [InlineData(ReceiptStatus.RetryLater)]
    public async Task ReplaysDecisionMadeBetweenConnections(ReceiptStatus status)
    {
        using var original = await Connect(alice);
        await ReadSnapshot(original, 0);
        var id = Guid.NewGuid();
        await Reply(original, 0, id, []);
        var packet = await receiver.Next(Token);
        original.Abort();
        await connectionEnded.Task.WaitAsync(Token);
        receiver.Decide(status);

        using var retry = await Connect(alice);
        await ReadSnapshot(retry, 0);
        await Reply(retry, 0, id, []);
        await ExpectReceipt(retry, packet, status.ToString());
        Assert.False(receiver.HasPacket);
        if (status == ReceiptStatus.RetryLater)
        {
            await Reply(retry, 0, id, []);
            Assert.Equal(id, (await receiver.Next(Token)).MessageId);
            receiver.Decide(ReceiptStatus.Accepted);
            await ExpectReceipt(retry, packet, "Accepted");
        }
        await retry.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task BattleEndCancelsPendingAdmissionEvenWhenNoSocketIsConnected()
    {
        using var socket = await Connect(alice);
        await ReadSnapshot(socket, 0);
        await Reply(socket, 0, Guid.NewGuid(), []);
        await receiver.Next(Token);
        socket.Abort();
        await connectionEnded.Task.WaitAsync(Token);
        Assert.False(receiver.LastDecision.IsCompleted);

        runtime.Fire = true;
        server.RunBattleToCompletion(battleId);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => receiver.LastDecision.WaitAsync(Token));
        Assert.True(receiver.LastDecision.IsCanceled);
    }

    [Fact]
    public async Task ConflictingReplayCannotReplacePendingOrdersOrChangeTheirStep()
    {
        var id = Guid.NewGuid();
        using var original = await Connect(alice);
        await ReadSnapshot(original, 0);
        await Reply(original, 0, id, []);
        var packet = await receiver.Next(Token);
        using var other = await Connect(alice);
        await ReadSnapshot(other, 0);
        await Reply(other, 0, id, [new { Kind = "Fire", ShipId = 10 }]);
        await ExpectReceipt(other, packet, "Rejected");
        await Reply(other, 1, id, []);
        await ExpectReceipt(other, packet with { ReplyToStep = 1 }, "Rejected");
        await Reply(other, 0, id, []);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(other, packet, "Accepted");
        await ExpectReceipt(original, packet, "Accepted");
        Assert.False(receiver.HasPacket);
        await other.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await original.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task IsolatesSimultaneousBattlesAndReconnectsAfterDisconnect()
    {
        var otherId = server.RunMatchmaking().Battle!.BattleId;
        server.StartBattle(otherId);
        using var first = await Connect(alice);
        using var other = await Connect(alice, otherId);
        await ReadSnapshot(first, 0);
        await ReadSnapshot(other, 0, otherId);

        var id = Guid.NewGuid();
        await Reply(other, 0, id, [], otherId);
        var packet = await receiver.Next(Token);
        Assert.Equal(otherId, packet.BattleId);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(other, packet, "Accepted");
        server.ExecuteBattleTurn(otherId);
        await ReadSnapshot(other, 1, otherId);
        await Reply(first, 0, id, []);
        packet = await receiver.Next(Token);
        Assert.Equal(battleId, packet.BattleId);
        receiver.Decide(ReceiptStatus.Accepted);
        await ExpectReceipt(first, packet, "Accepted");
        first.Abort();
        using var retry = await Connect(alice);
        await ReadSnapshot(retry, 0);
        await retry.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await other.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    [Fact]
    public async Task BoundedReceiverOnlyConfirmsPacketsWrittenToQueue()
    {
        var queue = new BoundedReceiver(1);
        var first = new AgentPacket(battleId, alice.PlayerId, 100, Guid.NewGuid(), []);
        var second = new AgentPacket(battleId, bob.PlayerId, 100, Guid.NewGuid(), []);
        Assert.Equal(ReceiptStatus.Accepted, await queue.ReceiveAsync(first, Token));
        Assert.Equal(ReceiptStatus.RetryLater, await queue.ReceiveAsync(second, Token));
        Assert.Same(first, await queue.Packets.ReadAsync(Token));
        Assert.False(queue.Packets.TryRead(out _));
        Assert.Equal(ReceiptStatus.Accepted, await queue.ReceiveAsync(second, Token));
        Assert.Same(second, await queue.Packets.ReadAsync(Token));
    }

    private async Task Denied(string? authorization, HttpStatusCode expected, Uri? uri = null)
    {
        using var socket = new ClientWebSocket();
        socket.Options.CollectHttpResponseDetails = true;
        if (authorization != null)
            socket.Options.SetRequestHeader("Authorization", authorization);
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(uri ?? Address, Token));
        Assert.Equal(expected, socket.HttpStatusCode);
    }

    private async Task<ClientWebSocket> Connect(AuthSession session, int? target = null)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {session.Token}");
        await socket.ConnectAsync(new Uri(Address, (target ?? battleId).ToString()), Token);
        return socket;
    }

    private async Task Invalid(string text, WebSocketCloseStatus status = WebSocketCloseStatus.PolicyViolation,
        WebSocketMessageType type = WebSocketMessageType.Text, bool end = true)
    {
        using var socket = await Connect(alice);
        await ReadSnapshot(socket, 0);
        await socket.SendAsync(Encoding.UTF8.GetBytes(text), type, end, Token);
        await ExpectClose(socket, status);
    }

    private async Task ExpectClose(ClientWebSocket socket, WebSocketCloseStatus expected)
    {
        var result = await socket.ReceiveAsync(new byte[256], Token);
        Assert.Equal(WebSocketMessageType.Close, result.MessageType);
        Assert.Equal(expected, socket.CloseStatus);
    }

    private Task Reply(ClientWebSocket socket, int step, Guid id, object[] orders, int? target = null) =>
        socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new
        {
            BattleId = target ?? battleId, ReplyToStep = step, MessageId = id, Orders = orders
        }), WebSocketMessageType.Text, true, Token);

    private async Task<JsonElement> ReadMessage(ClientWebSocket socket, byte[]? buffer = null)
    {
        buffer ??= new byte[8192];
        var count = 0;
        WebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(new ArraySegment<byte>(buffer, count, buffer.Length - count), Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            count += result.Count;
        } while (!result.EndOfMessage);
        return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, count));
    }

    private async Task ExpectReceipt(ClientWebSocket socket, AgentPacket packet, string status)
    {
        var root = await ReadMessage(socket);
        Assert.Equal(packet.BattleId, root.GetProperty("BattleId").GetInt32());
        Assert.Equal(packet.ReplyToStep, root.GetProperty("ReplyToStep").GetInt32());
        Assert.Equal(packet.MessageId, root.GetProperty("MessageId").GetGuid());
        Assert.Equal(status, root.GetProperty("Status").GetString());
    }

    private async Task<BattleSnapshot> ReadSnapshot(ClientWebSocket socket, int step, int? target = null)
    {
        var root = await ReadMessage(socket);
        Assert.Equal(target ?? battleId, root.GetProperty("BattleId").GetInt32());
        Assert.Equal(step, root.GetProperty("Step").GetInt32());
        var snapshot = root.GetProperty("Snapshot").Deserialize<BattleSnapshot>(
            new JsonSerializerOptions { Converters = { new JsonStringEnumConverter() } })!;
        Assert.Equal(step, snapshot.Step);
        return snapshot;
    }

    private sealed class StubReceiver : Receiver
    {
        private readonly Channel<AgentPacket> packets = Channel.CreateUnbounded<AgentPacket>();
        private readonly Channel<ReceiptStatus> decisions = Channel.CreateUnbounded<ReceiptStatus>();
        public bool AutoAccept { get; set; }
        public Task<ReceiptStatus> LastDecision { get; private set; } = null!;
        public bool HasPacket => packets.Reader.TryPeek(out _);
        public ValueTask<AgentPacket> Next(CancellationToken token) => packets.Reader.ReadAsync(token);
        public void Decide(ReceiptStatus status) => decisions.Writer.TryWrite(status);

        public ValueTask<ReceiptStatus> ReceiveAsync(AgentPacket packet, CancellationToken cancellation)
        {
            if (AutoAccept)
            {
                packets.Writer.TryWrite(packet);
                return ValueTask.FromResult(ReceiptStatus.Accepted);
            }
            var decision = decisions.Reader.ReadAsync(cancellation).AsTask();
            LastDecision = decision;
            packets.Writer.TryWrite(packet);
            return new ValueTask<ReceiptStatus>(decision);
        }
    }

    private sealed class TestRuntime : IProgramRuntime
    {
        public bool Fire { get; set; }
        public IReadOnlySet<string> SupportedLanguages { get; } = new HashSet<string> { "test" };
        public ProgramLaunchResult Launch(string language, string sourceCode) => ProgramLaunchResult.Success(new Session(this));
        private sealed class Session(TestRuntime runtime) : IPlayerProgramSession
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) =>
                runtime.Fire && playerId == 1 ? [BattleOrder.Fire(playerId, 10)] : [];
            public void Dispose() { }
        }
    }
}
