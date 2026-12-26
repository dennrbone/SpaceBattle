using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text.Json.Serialization;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

public static class Program
{
    public static Task Main(string[] args) => CreateApplication(args).RunAsync();

    internal static WebApplication CreateApplication(string[] args)
    {
        var builder = WebApplication.CreateBuilder(new WebApplicationOptions
        {
            Args = args,
            ContentRootPath = AppContext.BaseDirectory
        });
        builder.Configuration.AddJsonFile("server.json", optional: false).AddEnvironmentVariables().AddCommandLine(args);
        var options = builder.Configuration.GetRequiredSection("SpaceBattle").Get<ServerOptions>()!;

        builder.WebHost.UseUrls(options.Url);
        builder.Services.AddSingleton(options);
        builder.Services.AddSingleton<SpaceBattleServer>();
        builder.Services.AddSingleton<BrowserLobby>();
        builder.Services.ConfigureHttpJsonOptions(json =>
            json.SerializerOptions.Converters.Add(new JsonStringEnumConverter()));
        builder.Services.AddSingleton(_ => new BattleServer(options.WorkerCount, options.CommandQuantum,
            options.InboxCapacity, options.GameQueueCapacity, options.QuantumMilliseconds));
        builder.Services.AddHostedService(services => new ServerLifecycle(services.GetRequiredService<BattleServer>(), options));

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            if (AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
                && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
                && header.Parameter is not null)
            {
                foreach (var (playerId, token) in options.AgentTokens)
                {
                    if (!string.Equals(token, header.Parameter, StringComparison.Ordinal))
                        continue;

                    context.User = new ClaimsPrincipal(new ClaimsIdentity(
                        [new Claim(ClaimTypes.NameIdentifier, playerId.ToString(System.Globalization.CultureInfo.InvariantCulture))], "Bearer"));
                    break;
                }
            }

            await next(context);
        });
        app.UseWebSockets();
        app.MapGet("/health", () => Results.Ok());
        app.MapBattleWebSockets(app.Services.GetRequiredService<BattleServer>());
        app.MapBrowserEndpoints();

        var lifecycle = app.Services.GetServices<IHostedService>().OfType<ServerLifecycle>().Single();
        app.Lifetime.ApplicationStopping.Register(lifecycle.BeginShutdown);
        return app;
    }

    private sealed class ServerLifecycle(BattleServer server, ServerOptions options) : IHostedService
    {
        private readonly SnapshotStore snapshots = new(options.SnapshotPath);
        private bool started;

        public async Task StartAsync(CancellationToken cancellationToken)
        {
            var saved = await snapshots.LoadAsync(cancellationToken);
            if (saved is not null)
                server.Restore(saved);
            else
                foreach (var game in options.Games)
                    server.AddGame(game.GameId, game.Config, game.FirstPlayerId, game.SecondPlayerId);

            started = true;
        }

        public void BeginShutdown()
        {
            if (started)
                _ = server.StopAndSaveAsync(snapshots);
        }

        public Task StopAsync(CancellationToken cancellationToken) =>
            started ? server.StopAndSaveAsync(snapshots) : Task.CompletedTask;
    }
}
