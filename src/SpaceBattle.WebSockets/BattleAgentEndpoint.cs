using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

public static class BattleAgentEndpoint
{
    private const int MaxMessageBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private sealed record Reply(int BattleId, int ReplyToStep, Guid MessageId, AgentOrder[] Orders);

    public static IEndpointConventionBuilder MapBattleAgents(this IEndpointRouteBuilder routes,
        SpaceBattleServer server, Receiver receiver)
    {
        var store = new ReceiptStore(receiver);
        return routes.MapGet("/ws/battles/{battleId:int}", (HttpContext context, int battleId) =>
            HandleAsync(context, battleId, server, store));
    }

    private static async Task HandleAsync(HttpContext context, int battleId, SpaceBattleServer server, ReceiptStore store)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (!AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
            || !header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
            || !Guid.TryParse(header.Parameter, out var token)
            || server.FindSession(token) is not { } session)
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        var updates = new SnapshotQueue();
        using var subscription = server.SubscribeAgent(session, battleId, updates);
        if (subscription is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        var cancellation = context.RequestAborted;
        try
        {
            await SendAsync(socket, battleId, subscription.InitialSnapshot, cancellation);
            await ExchangeAsync(socket, updates, store.For(subscription), session.PlayerId, battleId, cancellation);
        }
        catch (WebSocketException)
        {
            // The peer disconnected without a closing handshake.
            socket.Abort();
        }
    }

    private static async Task ExchangeAsync(WebSocket socket, SnapshotQueue updates,
        BattleReceipts receipts, int playerId, int battleId, CancellationToken cancellation)
    {
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(cancellation);
        var buffer = new byte[MaxMessageBytes];
        var incoming = ReceiveAsync(socket, buffer, receipts, playerId, battleId, lifetime.Token);
        var next = updates.ReadAsync(lifetime.Token);
        try
        {
            // Only this loop writes to the socket. Snapshot delivery stays live during admission.
            while (true)
            {
                if (await Task.WhenAny(incoming, next) == incoming)
                {
                    var (close, receipt) = await incoming;
                    if (close is { } status)
                    {
                        await socket.CloseOutputAsync(status, status.ToString(), cancellation);
                        return;
                    }

                    var payload = JsonSerializer.SerializeToUtf8Bytes(receipt, Json);
                    await socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellation);
                    receipt!.Delivered();
                    incoming = ReceiveAsync(socket, buffer, receipts, playerId, battleId, lifetime.Token);
                    continue;
                }

                var snapshot = await next;
                await SendAsync(socket, battleId, snapshot, cancellation);
                if (snapshot.Status != BattleStatus.InProgress)
                {
                    // Cancelling a pending ReceiveAsync aborts the socket. Complete the handshake first.
                    lifetime.CancelAfter(TimeSpan.FromSeconds(5));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Battle finished", lifetime.Token);
                    return;
                }
                next = updates.ReadAsync(lifetime.Token);
            }
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(incoming, next).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task<(WebSocketCloseStatus? Close, Receipt? Receipt)> ReceiveAsync(
        WebSocket socket, byte[] buffer, BattleReceipts receipts, int playerId, int battleId, CancellationToken cancellation)
    {
        var length = 0;
        while (true)
        {
            var frame = await socket.ReceiveAsync(buffer.AsMemory(length), cancellation);
            if (frame.MessageType == WebSocketMessageType.Close)
                return (WebSocketCloseStatus.NormalClosure, null);
            if (frame.MessageType != WebSocketMessageType.Text)
                return (WebSocketCloseStatus.InvalidMessageType, null);

            length += frame.Count;
            if (frame.EndOfMessage)
                break;
            if (length == buffer.Length)
                return (WebSocketCloseStatus.MessageTooBig, null);
        }

        Reply? reply;
        try
        {
            reply = JsonSerializer.Deserialize<Reply>(buffer.AsSpan(0, length), Json);
        }
        catch (JsonException)
        {
            return (WebSocketCloseStatus.InvalidPayloadData, null);
        }
        if (reply?.Orders is null || reply.BattleId != battleId || reply.MessageId == Guid.Empty
            || Array.Exists(reply.Orders, order => order is null))
            return (WebSocketCloseStatus.PolicyViolation, null);

        var orders = Array.ConvertAll(reply.Orders, order => BattleOrder.FromAgent(playerId, order));
        var packet = new AgentPacket(battleId, playerId, reply.ReplyToStep, reply.MessageId, orders);
        return (null, await receipts.ReceiveAsync(packet, cancellation));
    }

    private static Task SendAsync(WebSocket socket, int battleId, BattleSnapshot snapshot, CancellationToken cancellation)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(new { BattleId = battleId, snapshot.Step, Snapshot = snapshot }, Json);
        return socket.SendAsync(payload, WebSocketMessageType.Text, true, cancellation);
    }

    private sealed class SnapshotQueue : IBattleObserver
    {
        private readonly Channel<BattleSnapshot> snapshots = Channel.CreateBounded<BattleSnapshot>(
            new BoundedChannelOptions(1) { FullMode = BoundedChannelFullMode.DropOldest });

        public void OnUpdate(BattleUpdate update) => snapshots.Writer.TryWrite(update.Snapshot);
        public Task<BattleSnapshot> ReadAsync(CancellationToken cancellation) =>
            snapshots.Reader.ReadAsync(cancellation).AsTask();
    }
}
