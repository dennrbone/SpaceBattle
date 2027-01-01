using Microsoft.AspNetCore.Http.Features;

namespace SpaceBattle.Server;

internal static class MigrationEndpoints
{
    internal static void MapMigration(this WebApplication app, MigrationOptions options, BattleMigration service,
        int capacity, TimeSpan? timeout)
    {
        var control = app.MapGroup("/control/battles");
        control.AddEndpointFilter((context, next) => MigrationOptions.Authorizes(context.HttpContext, options.ManagementToken)
            ? next(context) : ValueTask.FromResult<object?>(Results.Unauthorized()));

        control.MapPost("/{id:int}", (HttpContext context, int id) => RunAsync(async () =>
        {
            var request = await ReadAsync<StartBattleRequest>(context);
            await service.CreateAsync(id, request, capacity, timeout);
            return Results.Created($"/ws/battles/{id}", new { battleId = id });
        }));
        control.MapPost("/{id:int}/save", (HttpContext context, int id) => RunAsync(async () =>
        {
            var snapshot = await service.CheckpointAsync(id);
            context.Response.Headers["X-SpaceBattle-Written-Bytes"] =
                service.BytesWritten.ToString(System.Globalization.CultureInfo.InvariantCulture);
            return Results.Json(snapshot, BattleStore.Json);
        }));
        control.MapPost("/{id:int}/transfer", (HttpContext context, int id) => RunAsync(async () =>
        {
            var request = await ReadAsync<MoveBattleRequest>(context);
            var outcome = await service.MoveAsync(id, request);
            return Results.Json(outcome, BattleStore.Json);
        }));
        control.MapGet("/{id:int}/transfers/{transferId:guid}", (int id, Guid transferId) =>
            Status(service.GetStatus(id, transferId)));

        app.MapPost("/internal/transfers/{id:int}/{transferId:guid}/{operation}",
            (HttpContext context, int id, Guid transferId, string operation) =>
            {
                if (!int.TryParse(context.Request.Headers["X-SpaceBattle-Node"].ToString(), out var source) ||
                    !options.Peers.TryGetValue(source, out var peer) || !MigrationOptions.Authorizes(context, peer.Token))
                    return Task.FromResult(Results.Unauthorized());

                if (context.Features.Get<IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
                    limit.MaxRequestBodySize = null;

                return RunAsync(async () =>
                {
                    if (operation is not ("stage" or "commit" or "status" or "abort"))
                        return Results.NotFound();
                    var offer = operation is "stage" or "commit" ? await ReadAsync<TransferOffer>(context) : null;
                    var ticket = offer is null ? await ReadAsync<TransferTicket>(context) : offer.Ticket;
                    if (ticket is null || ticket.Source != source || ticket.Target != options.Node ||
                        id != ticket.BattleId || transferId != ticket.TransferId)
                        return Results.BadRequest();

                    return Status(await service.IncomingAsync(operation, ticket, offer?.Snapshot, offer?.SourceDescription));
                });
            });
    }

    private static IResult Status(MigrationResult? result) =>
        result is null ? Results.NotFound() : Results.Json(result, BattleStore.Json);

    private static async Task<T> ReadAsync<T>(HttpContext context) where T : class =>
        await context.Request.ReadFromJsonAsync<T>(BattleStore.Json, context.RequestAborted)
        ?? throw new InvalidDataException("A JSON request body is required.");

    private static async Task<IResult> RunAsync(Func<Task<IResult>> operation)
    {
        try
        {
            return await operation();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound();
        }
        catch (InvalidOperationException error)
        {
            return Results.Conflict(new { error = error.Message });
        }
        catch (Exception error) when (error is InvalidDataException or FormatException or ArgumentException or
            System.Text.Json.JsonException or NullReferenceException or BadHttpRequestException)
        {
            return Results.BadRequest(new { error = "Malformed or incompatible battle data." });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return Results.StatusCode(StatusCodes.Status503ServiceUnavailable);
        }
    }
}
