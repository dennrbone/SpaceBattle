using System.Net.Http.Headers;
using System.Net.WebSockets;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using SpaceBattle.Core;

namespace SpaceBattle.WebSockets;

public static class BattleAgentEndpoint
{
    private const int MaxMessageBytes = 64 * 1024;
    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        RespectRequiredConstructorParameters = true,
        AllowDuplicateProperties = false,
        Converters =
        {
            new JsonStringEnumConverter<BattleOrderKind>(allowIntegerValues: false),
            new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false)
        }
    };

    private sealed record Reply(string Type, int BattleId, int ReplyToStep, Guid MessageId, AgentOrder[] Orders);

    private sealed record Receipt(int BattleId, int ReplyToStep, Guid MessageId, string Status,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ReplyReceipt? Reason,
        [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? ExpectedReplyToStep)
    {
        public string Type => "ordersReceipt";
    }

    private sealed record FinishedMessage(int BattleId, int Step, BattleSnapshot? Snapshot, BattleEndReason Reason)
    {
        public string Type => "battleFinished";
        public string Status => JsonNamingPolicy.CamelCase.ConvertName(
            Reason == BattleEndReason.Natural ? Snapshot!.Status.ToString() : Reason.ToString());
        public int? WinnerPlayerId => Snapshot?.WinnerPlayerId;
    }

    public static IEndpointConventionBuilder MapBattleAgents(this IEndpointRouteBuilder routes,
        SpaceBattleServer server, BattleScheduler scheduler, BattleAgentSnapshots snapshots, Func<int, int, Uri?>? reconnect = null)
    {
        var stopping = routes.ServiceProvider.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping;
        return routes.MapGet("/ws/battles/{battleId:int}", (HttpContext context, int battleId) =>
            HandleAsync(context, battleId, server, scheduler.Receiver, snapshots, stopping, reconnect));
    }

    private static async Task HandleAsync(HttpContext context, int battleId, SpaceBattleServer server,
        Receiver receiver, BattleAgentSnapshots snapshots, CancellationToken stopping, Func<int, int, Uri?>? reconnect)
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

        var playerId = session.PlayerId;
        var moved = reconnect?.Invoke(battleId, playerId);
        var finished = receiver.GetBattleFinished(battleId, playerId);
        if (moved is null && finished is null)
        {
            context.Response.StatusCode = StatusCodes.Status403Forbidden;
            return;
        }

        if (snapshots.TryAttach(battleId, playerId) is not { } connection)
        {
            context.Response.StatusCode = StatusCodes.Status429TooManyRequests;
            return;
        }

        try
        {
            using var socket = await context.WebSockets.AcceptWebSocketAsync();
            using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(context.RequestAborted, stopping);
            try
            {
                moved ??= reconnect?.Invoke(battleId, playerId);
                if (moved is not null)
                    connection.EnqueueMove(new MovedMessage(battleId, moved));
                else if (receiver.GetOpenRequest(battleId, playerId) is { } open)
                    connection.EnqueueSnapshot(open);
                await ExchangeAsync(socket, connection, receiver, playerId, battleId, finished, lifetime);
            }
            catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
            {
                socket.Abort();
            }
            catch (WebSocketException)
            {
                socket.Abort();
            }
        }
        finally
        {
            snapshots.Detach(battleId, playerId, connection);
        }
    }

    private static async Task ExchangeAsync(WebSocket socket, AgentConnection connection,
        Receiver receiver, int playerId, int battleId, Task<BattleFinished>? battleFinished, CancellationTokenSource lifetime)
    {
        var notification = battleFinished is null ? Task.CompletedTask : SendFinishedAsync(connection, battleFinished, lifetime.Token);
        var send = SendAsync(socket, connection, lifetime.Token);
        var receive = ReceiveAsync(socket, connection, receiver, playerId, battleId, lifetime.Token);
        try
        {
            var finished = await Task.WhenAny(send, receive, connection.Ended);
            if (finished == receive)
            {
                await receive;
                // The reader has queued a closing frame. Give the writer time to flush it.
                lifetime.CancelAfter(TimeSpan.FromSeconds(5));
                finished = await Task.WhenAny(send, connection.Ended);
            }
            await finished;
            if (finished == send && socket.State == WebSocketState.CloseSent)
            {
                // Canceling a pending socket read immediately would reset the connection
                // before the peer can receive the move notification and closing frame.
                lifetime.CancelAfter(TimeSpan.FromSeconds(5));
                await receive;
            }
        }
        finally
        {
            lifetime.Cancel();
            await Task.WhenAll(send, receive, notification).ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private static async Task SendFinishedAsync(AgentConnection connection, Task<BattleFinished> battleFinished,
        CancellationToken cancellation)
    {
        var result = await battleFinished.WaitAsync(cancellation);
        connection.Enqueue(new FinishedMessage(result.BattleId, result.Step, result.Snapshot, result.Reason));
    }

    private static async Task SendAsync(WebSocket socket, AgentConnection connection, CancellationToken cancellation)
    {
        while (true)
        {
            var message = await connection.Outgoing.ReadAsync(cancellation);
            if (message is WebSocketCloseStatus close)
            {
                await socket.CloseOutputAsync(close, close.ToString(), cancellation);
                return;
            }

            var payload = JsonSerializer.SerializeToUtf8Bytes(message, Json);
            await socket.SendAsync(payload.AsMemory(), WebSocketMessageType.Text, true, cancellation);
            if (message is MovedMessage)
            {
                await socket.CloseOutputAsync(WebSocketCloseStatus.EndpointUnavailable, "battleMoved", cancellation);
                return;
            }
        }
    }

    private static async Task ReceiveAsync(WebSocket socket, AgentConnection connection, Receiver receiver,
        int playerId, int battleId, CancellationToken cancellation)
    {
        var buffer = new byte[MaxMessageBytes];
        while (true)
        {
            var (close, reply) = await ReadReplyAsync(socket, buffer, battleId, cancellation);
            if (close is { } status)
            {
                connection.Enqueue(status);
                return;
            }

            var orders = Array.ConvertAll(reply!.Orders, order => BattleOrder.FromAgent(playerId, order));
            ValueTask<(ReplyReceipt Receipt, int? ExpectedStep)> pending;
            lock (connection.AdmissionGate)
            {
                if (connection.Ended.IsCompleted)
                    return;
                pending = receiver.ReceiveAsync(battleId, playerId, reply.ReplyToStep, reply.MessageId, orders);
            }
            var (receipt, expectedStep) = pending.IsCompletedSuccessfully
                ? pending.Result : await pending.AsTask().WaitAsync(cancellation);
            var (wireStatus, reason) = receipt switch
            {
                ReplyReceipt.Accepted => ("accepted", (ReplyReceipt?)null),
                ReplyReceipt.RetryLater => ("retryLater", (ReplyReceipt?)null),
                _ => ("rejected", (ReplyReceipt?)receipt)
            };
            if (!connection.Enqueue(new Receipt(battleId, reply.ReplyToStep, reply.MessageId, wireStatus, reason,
                expectedStep)))
                return;
        }
    }

    private static async Task<(WebSocketCloseStatus? Close, Reply? Reply)> ReadReplyAsync(
        WebSocket socket, byte[] buffer, int battleId, CancellationToken cancellation)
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
        if (reply?.Orders is null || reply.Type != "orders" || reply.BattleId != battleId || reply.MessageId == Guid.Empty
            || Array.Exists(reply.Orders, order => order is null))
            return (WebSocketCloseStatus.PolicyViolation, null);

        return (null, reply);
    }
}
