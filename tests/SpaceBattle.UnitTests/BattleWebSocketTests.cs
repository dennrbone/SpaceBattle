using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpaceBattle.Core;
using SpaceBattle.Server;
using Xunit.Abstractions;

namespace SpaceBattle.UnitTests;

public sealed class BattleWebSocketTests(ITestOutputHelper output)
{
    [Fact]
    public async Task TwoAgentsReceiveSnapshotsAndRecoverAnAcceptedPacketAfterDisconnect()
    {
        using var server = new BattleServer(commandQuantum: 1);
        server.AddGame(1, ServerQueueTests.NewGame(), 1, 2);
        server.AddGame(2, ServerQueueTests.NewGame(), 1, 2);
        await using var host = await StartHost(server);
        using var token = new CancellationTokenSource(ServerQueueTests.Timeout);
        using var first = await Connect(host, "first", token.Token);
        using var second = await Connect(host, "second", token.Token);
        var original = await Read(first, token.Token);
        Assert.Equal("battleSnapshot", original.GetProperty("type").GetString());
        Assert.Equal(0, original.GetProperty("step").GetInt32());
        Assert.Equal(0, (await Read(second, token.Token)).GetProperty("step").GetInt32());

        using var connected = await Connect(host, "first", token.Token);
        Assert.Equal(original.GetRawText(), (await Read(connected, token.Token)).GetRawText());

        var messageId = Guid.NewGuid();
        var orders = """[{"kind":"Move","shipId":10},{"kind":"Move","shipId":20}]""";
        var packet = Packet(1, 0, messageId, orders);
        var bytes = Encoding.UTF8.GetBytes(packet);
        await connected.SendAsync(bytes.AsMemory(0, 20), WebSocketMessageType.Text, false, token.Token);
        await connected.SendAsync(bytes.AsMemory(20), WebSocketMessageType.Text, true, token.Token);

        await Send(second, Packet(1, 0, Guid.NewGuid()), token.Token);
        var next = await ReadTick(second, token.Token);
        Assert.Equal(1, next.GetProperty("step").GetInt32());
        var ships = next.GetProperty("snapshot").GetProperty("ships");
        Assert.Equal(2, ships[0].GetProperty("position").GetProperty("x").GetInt32());
        Assert.Equal(1, ships[1].GetProperty("position").GetProperty("x").GetInt32());
        connected.Abort(); // Deliberately leave the accepted receipt unread.

        using var replacement = await Connect(host, "first", token.Token);
        Assert.Equal(next.GetRawText(), (await Read(replacement, token.Token)).GetRawText());
        await Send(replacement, packet, token.Token);
        var replay = await Read(replacement, token.Token);
        Assert.Equal(messageId, replay.GetProperty("messageId").GetGuid());
        Assert.Equal("accepted", replay.GetProperty("status").GetString());
        await Send(replacement, Packet(1, 0, Guid.NewGuid()), token.Token);
        var stale = await Read(replacement, token.Token);
        Assert.Equal("staleReply", stale.GetProperty("reason").GetString());
        Assert.Equal(1, stale.GetProperty("expectedReplyToStep").GetInt32());

        await Send(replacement, Packet(1, 1, Guid.NewGuid()), token.Token);
        await Send(second, Packet(1, 1, Guid.NewGuid()), token.Token);
        var afterReplay = await ReadTick(replacement, token.Token);
        Assert.Equal(2, afterReplay.GetProperty("step").GetInt32());
        Assert.Equal(2, afterReplay.GetProperty("snapshot").GetProperty("ships")[0].GetProperty("position").GetProperty("x").GetInt32());

        await replacement.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token.Token);
    }

    [Fact]
    public async Task EndpointValidatesAuthenticationGameBindingAndMessageFormat()
    {
        using var server = new BattleServer();
        server.AddGame(1, ServerQueueTests.NewGame(), 1, 2);
        await using var host = await StartHost(server);
        using var token = new CancellationTokenSource(ServerQueueTests.Timeout);
        using var http = new HttpClient();
        Assert.Equal(HttpStatusCode.BadRequest, (await http.GetAsync(new Uri(host.Urls.Single() + "/ws"), token.Token)).StatusCode);

        await ExpectHandshake(host, "invalid", "1", HttpStatusCode.Unauthorized, token.Token);
        await ExpectHandshake(host, "no-identity", "1", HttpStatusCode.Unauthorized, token.Token);
        await ExpectHandshake(host, "bad-claim", "1", HttpStatusCode.Unauthorized, token.Token);
        await ExpectHandshake(host, "first", "x", HttpStatusCode.BadRequest, token.Token);
        await ExpectHandshake(host, "first", "2", HttpStatusCode.NotFound, token.Token);
        await ExpectHandshake(host, "outsider", "1", HttpStatusCode.Forbidden, token.Token);

        using var socket = await Connect(host, "first", token.Token);
        await Read(socket, token.Token);
        await Send(socket, Packet(2, 0, Guid.NewGuid()), token.Token);
        Assert.Equal("wrongGame", (await Read(socket, token.Token)).GetProperty("reason").GetString());

        foreach (var invalid in new[]
        {
            "{", "null", """{"type":"orders"}""", Packet(1, 0, Guid.Empty),
            Packet(1, 0, Guid.NewGuid()).Replace("orders\"", "other\""),
            Packet(1, 0, Guid.NewGuid(), "null"),
            Packet(1, 0, Guid.NewGuid(), "[" + string.Join(',', Enumerable.Repeat("""{"kind":"Move","shipId":10}""", 65)) + "]"),
            Packet(1, 0, Guid.NewGuid(), """[{"kind":0,"shipId":10}]""")
        })
        {
            await Send(socket, invalid, token.Token);
            Assert.Equal("invalidMessage", (await Read(socket, token.Token)).GetProperty("reason").GetString());
        }

        await Send(socket, Packet(1, 0, Guid.NewGuid(),
            """
            [{"kind":"RotateClockwise","shipId":10},{"kind":"RotateCounterClockwise","shipId":10},
             {"kind":"Fire","shipId":10},{"kind":"Refuel","shipId":10,"tankerShipId":20,"transferAmount":1}]
            """), token.Token);
        Assert.Equal("accepted", (await Read(socket, token.Token)).GetProperty("status").GetString());
    }

    [Theory]
    [InlineData(WebSocketMessageType.Binary, 1, WebSocketCloseStatus.InvalidMessageType)]
    [InlineData(WebSocketMessageType.Text, 16385, WebSocketCloseStatus.MessageTooBig)]
    public async Task EndpointClosesInvalidWebSocketFrames(WebSocketMessageType type, int size, WebSocketCloseStatus expected)
    {
        using var server = new BattleServer();
        server.AddGame(1, ServerQueueTests.NewGame(), 1, 2);
        await using var host = await StartHost(server);
        using var token = new CancellationTokenSource(ServerQueueTests.Timeout);
        using var socket = await Connect(host, "first", token.Token);
        await Read(socket, token.Token);
        await socket.SendAsync(new byte[size].AsMemory(), type, true, token.Token);
        await socket.ReceiveAsync(new byte[64].AsMemory(), token.Token);
        Assert.Equal(expected, socket.CloseStatus);
    }

    [Fact]
    public async Task FullOutboundQueueClosesTheSocketAndKeepsThePacketReceipt()
    {
        using var server = new BattleServer();
        server.AddGame(1, ServerQueueTests.NewGame(), 1, 2);
        var outgoing = Channel.CreateBounded<IServerMessage>(1);
        Assert.True(await server.Connect(1, 1, outgoing.Writer));

        var id = Guid.NewGuid();
        var bytes = Encoding.UTF8.GetBytes(Packet(1, 0, id));
        ValueTask<ValueWebSocketReceiveResult> Receive(Memory<byte> buffer, CancellationToken _)
        {
            bytes.CopyTo(buffer);
            return ValueTask.FromResult(new ValueWebSocketReceiveResult(bytes.Length, WebSocketMessageType.Text, true));
        }

        Assert.Equal(WebSocketCloseStatus.PolicyViolation,
            await BattleWebSocket.ReceiveAsync(Receive, server, 1, 1, outgoing.Writer, CancellationToken.None));
        var receipt = await server.Receive(new AgentOrders(1, 1, 0, id, []));
        Assert.Equal("accepted", receipt.Status);
    }

    [Fact]
    public async Task StoppedServerReturnsServiceUnavailableForNewConnections()
    {
        var server = new BattleServer();
        server.AddGame(1, ServerQueueTests.NewGame(), 1, 2);
        server.Dispose();
        await using var host = await StartHost(server);
        using var token = new CancellationTokenSource(ServerQueueTests.Timeout);
        await ExpectHandshake(host, "first", "1", HttpStatusCode.ServiceUnavailable, token.Token);
    }

    [Fact]
    public async Task MeasuresWebSocketThroughputAndLatencyWithScriptedAgents()
    {
        const int gameCount = 8;
        const int warmupRounds = 10;
        const int rounds = 250;
        using var server = new BattleServer(workerCount: 4);
        for (var gameId = 1; gameId <= gameCount; gameId++)
            server.AddGame(gameId, ServerQueueTests.NewGame() with { MeteoriteSpawnPeriod = null }, 1, 2);

        await using var host = await StartHost(server);
        using var token = new CancellationTokenSource(ServerQueueTests.Timeout);
        var agents = new List<(int GameId, int ShipId, ClientWebSocket Socket)>();
        try
        {
            for (var gameId = 1; gameId <= gameCount; gameId++)
            {
                agents.Add((gameId, 10, await Connect(host, "first", token.Token, gameId)));
                agents.Add((gameId, 20, await Connect(host, "second", token.Token, gameId)));
            }

            await Task.WhenAll(agents.Select(agent => Read(agent.Socket, token.Token)));
            await RunAll(0, warmupRounds);
            var elapsed = Stopwatch.StartNew();
            var latency = (await RunAll(warmupRounds, rounds)).SelectMany(sample => sample).Order().ToArray();
            elapsed.Stop();
            output.WriteLine(
                $"WebSocket loopback — {latency.Length / elapsed.Elapsed.TotalSeconds:F0} order packets/s, " +
                $"{latency.Length * 3 / elapsed.Elapsed.TotalSeconds:F0} total messages/s, " +
                $"median {latency[latency.Length / 2]:F2} ms, p95 {latency[(int)(latency.Length * 0.95)]:F2} ms.");

            await Task.WhenAll(agents.Select(agent => CloseAsync(agent.Socket, token.Token)));
        }
        finally
        {
            foreach (var agent in agents)
                agent.Socket.Dispose();
        }

        Task<double[][]> RunAll(int start, int count) =>
            Task.WhenAll(agents.Select(agent => RunAgent(agent.GameId, agent.ShipId, agent.Socket, start, count)));

        async Task<double[]> RunAgent(int gameId, int shipId, ClientWebSocket socket, int start, int count)
        {
            var latency = new double[count];
            var orders = $$"""[{"kind":"RotateClockwise","shipId":{{shipId}}}]""";
            for (var index = 0; index < count; index++)
            {
                var step = start + index;
                var messageId = Guid.NewGuid();
                var sent = Stopwatch.GetTimestamp();
                await Send(socket, Packet(gameId, step, messageId, orders), token.Token);
                var a = await Read(socket, token.Token);
                var b = await Read(socket, token.Token);
                latency[index] = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                var aIsReceipt = a.GetProperty("type").GetString() == "ordersReceipt";
                var receipt = aIsReceipt ? a : b;
                var snapshot = aIsReceipt ? b : a;
                Assert.Equal(messageId, receipt.GetProperty("messageId").GetGuid());
                Assert.Equal("accepted", receipt.GetProperty("status").GetString());
                Assert.Equal(gameId, snapshot.GetProperty("gameId").GetInt32());
                Assert.Equal(step + 1, snapshot.GetProperty("step").GetInt32());
            }

            return latency;
        }
    }

    private static async Task<WebApplication> StartHost(BattleServer server)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var host = builder.Build();
        host.Use(async (context, next) =>
        {
            var auth = AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
                ? header.Parameter
                : null;
            var player = auth switch { "first" => "1", "second" => "2", "outsider" => "3", "bad-claim" => "invalid", _ => null };
            if (auth == "no-identity")
                context.User = new ClaimsPrincipal();
            else if (player is not null)
                context.User = new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, player)], "test"));

            await next(context);
        });
        host.UseWebSockets();
        host.MapBattleWebSockets(server);
        await host.StartAsync();
        return host;
    }

    private static string Packet(int gameId, int step, Guid messageId, string orders = "[]") =>
        $$"""{"type":"orders","gameId":{{gameId}},"replyToStep":{{step}},"messageId":"{{messageId}}","playerId":2,"orders":{{orders}}}""";

    private static async Task<ClientWebSocket> Connect(WebApplication host, string player, CancellationToken token, int gameId = 1)
    {
        var socket = Socket(player);
        try
        {
            await socket.ConnectAsync(Address(host, gameId.ToString()), token);
            return socket;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static async Task ExpectHandshake(WebApplication host, string player, string gameId, HttpStatusCode expected, CancellationToken token)
    {
        using var socket = Socket(player);
        await Assert.ThrowsAsync<WebSocketException>(() => socket.ConnectAsync(Address(host, gameId), token));
        Assert.Equal(expected, socket.HttpStatusCode);
    }

    private static ClientWebSocket Socket(string player)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", $"Bearer {player}");
        socket.Options.CollectHttpResponseDetails = true;
        return socket;
    }

    private static Uri Address(WebApplication host, string gameId) =>
        new UriBuilder(host.Urls.Single()) { Scheme = "ws", Path = "/ws", Query = $"gameId={gameId}" }.Uri;

    private static Task Send(ClientWebSocket socket, string json, CancellationToken token) =>
        socket.SendAsync(Encoding.UTF8.GetBytes(json).AsMemory(), WebSocketMessageType.Text, true, token).AsTask();

    private static Task CloseAsync(ClientWebSocket socket, CancellationToken token) =>
        socket.CloseAsync(WebSocketCloseStatus.NormalClosure, null, token);

    private static async Task<JsonElement> ReadTick(ClientWebSocket socket, CancellationToken token)
    {
        var a = await Read(socket, token);
        var b = await Read(socket, token);
        return a.GetProperty("type").GetString() == "battleSnapshot" ? a : b;
    }

    private static async Task<JsonElement> Read(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        using var message = new MemoryStream();
        ValueWebSocketReceiveResult result;
        do
        {
            result = await socket.ReceiveAsync(buffer.AsMemory(), token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            message.Write(buffer, 0, result.Count);
        }
        while (!result.EndOfMessage);

        using var json = JsonDocument.Parse(message.ToArray());
        return json.RootElement.Clone();
    }
}
