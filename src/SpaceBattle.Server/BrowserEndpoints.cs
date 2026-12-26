using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal static class BrowserEndpoints
{
    private const string Cookie = "spacebattle_browser_session";

    internal static void MapBrowserEndpoints(this WebApplication app)
    {
        var api = app.MapGroup("/api");
        api.AddEndpointFilter(CheckRequest);

        api.MapPost("/register", (Credentials credentials, BrowserLobby lobby) =>
            Results.Ok(lobby.Register(credentials.Login, credentials.Password)));
        api.MapPost("/login", (Credentials credentials, BrowserLobby lobby, HttpContext context) =>
        {
            var session = lobby.Login(credentials.Login, credentials.Password);
            context.Response.Cookies.Append(Cookie, session.Token.ToString(), SessionCookie(context));
            return Results.NoContent();
        });

        var player = api.MapGroup("");
        player.AddEndpointFilter(Authenticate);
        player.MapPost("/logout", (BrowserLobby lobby, HttpContext context) =>
        {
            lobby.Logout(Session(context));
            context.Response.Cookies.Delete(Cookie, SessionCookie(context));
            return Results.NoContent();
        });
        player.MapGet("/lobby", (BrowserLobby lobby, HttpContext context) => lobby.Read(Session(context)));
        player.MapPost("/programs", (AgentSelection selection, BrowserLobby lobby, HttpContext context) =>
            lobby.SelectAgent(Session(context), selection.Agent));
        player.MapPost("/participation", (Participation request, BrowserLobby lobby, HttpContext context) =>
        {
            if (request.RulesText is null)
                lobby.Apply(Session(context), request.RuleSetIds!, request.ProgramVersionId);
            else
                lobby.Apply(Session(context), BrowserRules.Parse(request.RulesText), request.ProgramVersionId);
            return Results.NoContent();
        });
        player.MapPost("/participation/cancel", (BrowserLobby lobby, HttpContext context) =>
        {
            lobby.Cancel(Session(context));
            return Results.NoContent();
        });
        player.MapPost("/proposals/{proposalId:int}", (int proposalId, Decision decision, BrowserLobby lobby, HttpContext context) =>
        {
            lobby.Decide(Session(context), proposalId, decision.Accept);
            return Results.NoContent();
        });
        player.MapGet("/battles/{battleId:int}", (int battleId, BrowserLobby lobby, HttpContext context) =>
            lobby.ReadBattle(Session(context), battleId));
        player.MapGet("/battles/{battleId:int}/events", (int battleId, BrowserLobby lobby, HttpContext context) =>
            lobby.OpenFeed(Session(context), battleId));
    }

    private static async ValueTask<object?> CheckRequest(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        context.Response.Headers.CacheControl = "no-store";
        if (HttpMethods.IsPost(context.Request.Method) && context.Request.Headers["X-SpaceBattle"] != "1")
            return Results.BadRequest(new { message = "Missing browser request header." });

        try
        {
            return await next(invocation);
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
        catch (KeyNotFoundException)
        {
            return Results.NotFound(new { message = "Resource is unavailable." });
        }
        catch (ArgumentException error)
        {
            return Results.BadRequest(new { message = error.Message });
        }
        catch (FormatException error)
        {
            return Results.BadRequest(new { message = error.Message });
        }
        catch (InvalidOperationException error)
        {
            return Results.Conflict(new { message = error.Message });
        }
    }

    private static ValueTask<object?> Authenticate(EndpointFilterInvocationContext invocation, EndpointFilterDelegate next)
    {
        var context = invocation.HttpContext;
        var lobby = context.RequestServices.GetRequiredService<BrowserLobby>();
        if (!Guid.TryParse(context.Request.Cookies[Cookie], out var token) || lobby.FindSession(token) is not { } session)
            return ValueTask.FromResult<object?>(Results.Unauthorized());

        context.Features.Set(session);
        return next(invocation);
    }

    private static AuthSession Session(HttpContext context) => context.Features.Get<AuthSession>()!;

    private static CookieOptions SessionCookie(HttpContext context) => new()
    {
        HttpOnly = true, Secure = context.Request.IsHttps, SameSite = SameSiteMode.Strict, Path = "/api"
    };

    private sealed record Credentials(string Login, string Password);
    private sealed record AgentSelection([property: System.Text.Json.Serialization.JsonRequired] string Agent);
    private sealed record Participation(string[]? RuleSetIds, int ProgramVersionId, string? RulesText);
    private sealed record Decision(bool Accept);
}
