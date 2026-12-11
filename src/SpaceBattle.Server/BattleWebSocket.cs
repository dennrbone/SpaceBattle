using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

public static class BattleWebSocket
{
    private const int MaxMessageBytes = 16 * 1024;
    private const int MaxOrders = 64;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    // The host configures authentication and calls UseWebSockets before mapping the endpoint.
    public static IEndpointConventionBuilder MapBattleWebSockets(this IEndpointRouteBuilder endpoints, BattleServer server) =>
        endpoints.MapGet("/ws", (HttpContext context) => HandleAsync(context, server));

    private static async Task HandleAsync(HttpContext context, BattleServer server)
    {
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (context.User.Identity?.IsAuthenticated != true ||
            !int.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var playerId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }

        if (!int.TryParse(context.Request.Query["gameId"], out var gameId))
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        if (server.CheckAccess(gameId, playerId) is { } reason)
        {
            context.Response.StatusCode = reason == "unknownGame"
                ? StatusCodes.Status404NotFound
                : StatusCodes.Status403Forbidden;
            return;
        }

        var outgoing = Channel.CreateBounded<IServerMessage>(new BoundedChannelOptions(32) { SingleReader = true });
        if (!await server.Connect(gameId, playerId, outgoing.Writer))
        {
            context.Response.StatusCode = StatusCodes.Status503ServiceUnavailable;
            return;
        }

        using var socket = await context.WebSockets.AcceptWebSocketAsync();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted);
        var sending = IgnoreDisconnectAsync(() => SendAsync(socket, outgoing.Reader, cancellation.Token));
        WebSocketCloseStatus closeStatus = WebSocketCloseStatus.NormalClosure;
        var receiving = IgnoreDisconnectAsync(async () =>
        {
            closeStatus = await ReceiveAsync(socket.ReceiveAsync, server, gameId, playerId, outgoing.Writer, cancellation.Token);
        });

        await Task.WhenAny(sending, receiving);
        outgoing.Writer.TryComplete();
        await cancellation.CancelAsync();
        await Task.WhenAll(sending, receiving);
        await IgnoreDisconnectAsync(() => socket.CloseOutputAsync(closeStatus, null, context.RequestAborted));
    }

    private static async Task IgnoreDisconnectAsync(Func<Task> operation)
    {
        try
        {
            await operation();
        }
        catch (OperationCanceledException)
        {
        }
        catch (WebSocketException)
        {
            // The agent can reconnect and retry the same message identifier.
        }
    }

    private static async Task SendAsync(WebSocket socket, ChannelReader<IServerMessage> output, CancellationToken token)
    {
        await foreach (var message in output.ReadAllAsync(token))
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(message, message.GetType(), Json);
            await socket.SendAsync(bytes.AsMemory(), WebSocketMessageType.Text, true, token);
        }
    }

    internal static async Task<WebSocketCloseStatus> ReceiveAsync(
        Func<Memory<byte>, CancellationToken, ValueTask<ValueWebSocketReceiveResult>> receive,
        BattleServer server,
        int gameId,
        int playerId,
        ChannelWriter<IServerMessage> output,
        CancellationToken token)
    {
        var buffer = new byte[MaxMessageBytes + 1];
        while (true)
        {
            var length = 0;
            ValueWebSocketReceiveResult part;
            do
            {
                part = await receive(buffer.AsMemory(length), token);
                if (part.MessageType == WebSocketMessageType.Close)
                    return WebSocketCloseStatus.NormalClosure;

                if (part.MessageType != WebSocketMessageType.Text)
                    return WebSocketCloseStatus.InvalidMessageType;

                length += part.Count;
                if (length > MaxMessageBytes)
                    return WebSocketCloseStatus.MessageTooBig;
            }
            while (!part.EndOfMessage);

            var receipt = await InterpretAsync(buffer.AsMemory(0, length), server, gameId, playerId);
            if (!output.TryWrite(receipt))
                return WebSocketCloseStatus.PolicyViolation;
        }
    }

    private static Task<OrdersReceipt> InterpretAsync(
        ReadOnlyMemory<byte> bytes,
        BattleServer server,
        int gameId,
        int playerId)
    {
        WireOrders? packet;
        try
        {
            packet = JsonSerializer.Deserialize<WireOrders>(bytes.Span, Json);
        }
        catch (JsonException)
        {
            return Task.FromResult(new OrdersReceipt(gameId, 0, Guid.Empty, "rejected", "invalidMessage"));
        }

        if (packet is null)
            return Task.FromResult(new OrdersReceipt(gameId, 0, Guid.Empty, "rejected", "invalidMessage"));

        var message = new AgentOrders(packet.GameId, playerId, packet.ReplyToStep, packet.MessageId, []);
        if (packet.Type != "orders" || packet.MessageId == Guid.Empty || packet.Orders is null || packet.Orders.Length > MaxOrders)
            return Task.FromResult(OrdersReceipt.Rejected(message, "invalidMessage"));

        if (packet.GameId != gameId)
            return Task.FromResult(OrdersReceipt.Rejected(message, "wrongGame"));

        var orders = new BattleOrder[packet.Orders.Length];
        for (var index = 0; index < orders.Length; index++)
            orders[index] = packet.Orders[index].ToBattleOrder(playerId);

        return server.Receive(message with { Orders = orders });
    }

    private sealed record WireOrders(
        [property: JsonRequired] string Type,
        [property: JsonRequired] int GameId,
        [property: JsonRequired] int ReplyToStep,
        [property: JsonRequired] Guid MessageId,
        [property: JsonRequired] WireOrder[] Orders);

    private readonly record struct WireOrder(
        [property: JsonRequired] BattleOrderKind Kind,
        [property: JsonRequired] int ShipId,
        int TankerShipId,
        int TransferAmount)
    {
        internal BattleOrder ToBattleOrder(int playerId) => Kind switch
        {
            BattleOrderKind.Move => BattleOrder.Move(playerId, ShipId),
            BattleOrderKind.RotateClockwise => BattleOrder.RotateClockwise(playerId, ShipId),
            BattleOrderKind.RotateCounterClockwise => BattleOrder.RotateCounterClockwise(playerId, ShipId),
            BattleOrderKind.Fire => BattleOrder.Fire(playerId, ShipId),
            _ => BattleOrder.Refuel(playerId, ShipId, TankerShipId, TransferAmount)
        };
    }
}
