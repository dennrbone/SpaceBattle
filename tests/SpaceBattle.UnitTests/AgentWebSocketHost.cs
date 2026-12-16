using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using SpaceBattle.Core;
using SpaceBattle.WebSockets;

namespace SpaceBattle.UnitTests;

internal sealed record Packet(int BattleId, int PlayerId, int Step, Guid Id, IReadOnlyList<BattleOrder> Orders);

internal sealed class ReceiverStub : IReceiver
{
    private readonly HashSet<(int, int, Guid)> accepted = [];
    public readonly ConcurrentQueue<Packet> Attempts = new();
    public readonly ConcurrentQueue<Packet> Queue = new();
    public int Capacity = int.MaxValue;
    public Action OnQueued = () => { };
    public AgentReceipt Decision = AgentReceipt.Accepted;

    public AgentReceipt Receive(int battleId, int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        var packet = new Packet(battleId, playerId, replyToStep, messageId, orders);
        Attempts.Enqueue(packet);
        lock (accepted)
        {
            var key = (battleId, playerId, messageId);
            if (accepted.Contains(key))
                return AgentReceipt.Accepted;
            if (Decision != AgentReceipt.Accepted)
                return Decision;
            if (Capacity != int.MaxValue && Queue.Count >= Capacity)
                return AgentReceipt.RetryLater;
            accepted.Add(key);
            Queue.Enqueue(packet);
        }
        OnQueued();
        return AgentReceipt.Accepted;
    }
}

internal sealed class AgentWebSocketHost : IAsyncDisposable
{
    private readonly WebApplication app;
    private readonly CancellationTokenSource timeout = new(TimeSpan.FromSeconds(45));
    public CancellationToken Token => timeout.Token;
    public AgentSnapshots Snapshots { get; } = new();
    public ReceiverStub Receiver { get; } = new();

    public static BattleSnapshot Field(int step) => new(10, 10, step, BattleStatus.InProgress, null,
        [new ShipSnapshot(11, 1, new(3, 5), 0, new(1, 0), 8, 2, false, true),
         new ShipSnapshot(22, 2, new(7, 5), Math.PI, new(-1, 0), 8, 2, false, true)], [], []);

    private AgentWebSocketHost()
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        app = builder.Build();
        app.UseWebSockets();
        app.Use(async (context, next) =>
        {
            // Fixed test sessions. Production authentication belongs to the host.
            var session = context.Request.Headers.Authorization.ToString();
            if (session != "")
            {
                Claim[] claims = session switch
                {
                    "alice" => [new(ClaimTypes.NameIdentifier, "1")],
                    "bob" => [new(ClaimTypes.NameIdentifier, "2")],
                    "eve" => [new(ClaimTypes.NameIdentifier, "3")],
                    _ => []
                };
                context.User = new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
            }
            await next();
        });
        app.MapBattleAgents(Snapshots, Receiver);
        Snapshots.Publish(7, 1, 2, Field(100));
    }

    public static async Task<AgentWebSocketHost> Start()
    {
        var host = new AgentWebSocketHost();
        await host.app.StartAsync(host.Token);
        return host;
    }

    public Uri Url(int battleId = 7) => new($"{app.Urls.Single()}/battles/{battleId}/agent");

    public async Task<ClientWebSocket> Connect(string session = "alice", int battleId = 7)
    {
        var socket = new ClientWebSocket();
        socket.Options.SetRequestHeader("Authorization", session);
        await socket.ConnectAsync(new UriBuilder(Url(battleId)) { Scheme = "ws" }.Uri, Token);
        return socket;
    }

    public Task Send(ClientWebSocket client, object reply) =>
        client.SendAsync(JsonSerializer.SerializeToUtf8Bytes(reply), WebSocketMessageType.Text, true, Token);

    public async Task<JsonElement> Read(ClientWebSocket client)
    {
        var buffer = new byte[8192];
        var used = 0;
        WebSocketReceiveResult result;
        do
        {
            result = await client.ReceiveAsync(new ArraySegment<byte>(buffer, used, buffer.Length - used), Token);
            Assert.Equal(WebSocketMessageType.Text, result.MessageType);
            used += result.Count;
        } while (!result.EndOfMessage);
        return JsonSerializer.Deserialize<JsonElement>(buffer.AsSpan(0, used));
    }

    public async Task AssertSnapshot(ClientWebSocket client, int step = 100, int battle = 7)
    {
        var message = await Read(client);
        Assert.Equal("Snapshot", message.GetProperty("Type").GetString());
        Assert.Equal(battle, message.GetProperty("BattleId").GetInt32());
        Assert.Equal(step, message.GetProperty("Step").GetInt32());
        Assert.Equal(JsonSerializer.Serialize(Field(step)), message.GetProperty("Snapshot").GetRawText());
    }

    public async Task AssertReceipt(ClientWebSocket client, Guid id, string type, int step = 100, int battle = 7)
    {
        var message = await Read(client);
        Assert.Equal(type, message.GetProperty("Type").GetString());
        Assert.Equal(battle, message.GetProperty("BattleId").GetInt32());
        Assert.Equal(step, message.GetProperty("ReplyToStep").GetInt32());
        Assert.Equal(id, message.GetProperty("MessageId").GetGuid());
    }

    public async ValueTask DisposeAsync()
    {
        await app.StopAsync(Token);
        await app.DisposeAsync();
        timeout.Dispose();
    }
}
