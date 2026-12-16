using System.Net.WebSockets;
using System.Security.Claims;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

public static class AgentEndpoint
{
    public static IEndpointConventionBuilder MapBattleAgents(this IEndpointRouteBuilder endpoints,
        AgentSnapshots snapshots, IReceiver receiver) =>
        endpoints.MapGet("/battles/{battleId:int}/agent", (HttpContext context, int battleId) =>
            Connect(context, battleId, snapshots, receiver));

    private static async Task Connect(HttpContext context, int battleId, AgentSnapshots snapshots, IReceiver receiver)
    {
        if (context.User.Identity is not ClaimsIdentity { IsAuthenticated: true } identity ||
            !int.TryParse(identity.FindFirst(ClaimTypes.NameIdentifier)?.Value, out var playerId))
        {
            context.Response.StatusCode = StatusCodes.Status401Unauthorized;
            return;
        }
        if (!context.WebSockets.IsWebSocketRequest)
        {
            context.Response.StatusCode = StatusCodes.Status400BadRequest;
            return;
        }

        var subscription = snapshots.Subscribe(battleId, playerId);
        if (subscription is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            await Exchange(socket, subscription.Reader, battleId, playerId, receiver, context.RequestAborted);
        }
        catch (WebSocketException)
        {
            // A disconnected agent can replay its MessageId on a new socket.
        }
        finally
        {
            snapshots.Unsubscribe(battleId, playerId, subscription);
        }
    }

    private static async Task Exchange(WebSocket socket, ChannelReader<BattleSnapshot> snapshots,
        int battleId, int playerId, IReceiver receiver, CancellationToken token)
    {
        var buffer = new byte[64 * 1024];
        var used = 0;
        var available = snapshots.WaitToReadAsync(token).AsTask();
        var incoming = socket.ReceiveAsync(new ArraySegment<byte>(buffer), token);
        var status = WebSocketCloseStatus.NormalClosure;

        // Only this loop writes to the socket. Keep the pending read across server pushes.
        while (true)
        {
            if (await Task.WhenAny(available, incoming) == available)
            {
                if (!await available)
                    break;
                var snapshot = await snapshots.ReadAsync(token);
                await socket.SendAsync(AgentProtocol.Snapshot(battleId, snapshot), WebSocketMessageType.Text, true, token);
                available = snapshots.WaitToReadAsync(token).AsTask();
                continue;
            }

            var frame = await incoming;
            if (frame.MessageType == WebSocketMessageType.Close)
                break;
            if (frame.MessageType != WebSocketMessageType.Text)
            {
                status = WebSocketCloseStatus.InvalidMessageType;
                break;
            }

            used += frame.Count;
            if (frame.EndOfMessage)
            {
                byte[] receipt;
                try
                {
                    receipt = AgentProtocol.Forward(buffer.AsSpan(0, used), battleId, playerId, receiver);
                }
                catch (JsonException)
                {
                    status = WebSocketCloseStatus.InvalidPayloadData;
                    break;
                }
                await socket.SendAsync(receipt, WebSocketMessageType.Text, true, token);
                used = 0;
            }
            else if (used == buffer.Length)
            {
                status = WebSocketCloseStatus.MessageTooBig;
                break;
            }
            incoming = socket.ReceiveAsync(new ArraySegment<byte>(buffer, used, buffer.Length - used), token);
        }
        await socket.CloseOutputAsync(status, null, token);
    }
}
