using System.Net;
using System.Net.Http.Headers;
using SpaceBattle.Core;
using SpaceBattle.WebSockets;

namespace SpaceBattle.Server;

public static class Program
{
    public const long DefaultMaxConcurrentConnections = 1024;

    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args,
        IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? collisionStrategies = null,
        BattleScopeParent? scopeParent = null, TimeProvider? timeProvider = null) =>
        Build(args, ToVersioned(collisionStrategies), null, scopeParent, timeProvider);

    public static WebApplication Build(string[] args,
        IReadOnlyDictionary<string, CollisionStrategyRegistration>? collisionStrategies,
        BattleScopeParent? scopeParent = null, TimeProvider? timeProvider = null) =>
        Build(args, collisionStrategies, null, scopeParent, timeProvider);

    internal static WebApplication Build(string[] args,
        IReadOnlyDictionary<string, CollisionStrategyRegistration>? collisionStrategies,
        Func<IBattleSnapshotSink, IBattleSnapshotSink>? decorateSnapshots, BattleScopeParent? scopeParent = null,
        TimeProvider? timeProvider = null)
    {
        var builder = WebApplication.CreateBuilder(args);
        var settings = builder.Configuration.GetSection("BattleServer");
        var address = IPAddress.Parse(settings.GetValue("Address", "127.0.0.1"));
        var port = settings.GetValue("Port", 5080);
        var workers = settings.GetValue("Workers", 4);
        var incomingCapacity = settings.GetValue("IncomingCapacity", 2);
        var maxConnectionsPerPlayer = settings.GetValue("MaxConnectionsPerPlayer",
            BattleAgentSnapshots.DefaultMaxConnectionsPerPlayer);
        var snapshots = new BattleAgentSnapshots(settings.GetValue("OutgoingCapacity", 8), maxConnectionsPerPlayer);
        var replyTimeout = ParseReplyTimeout(settings.GetValue<int?>("ReplyTimeoutMs"));
        var maxConcurrentConnections = settings.GetValue("MaxConcurrentConnections", DefaultMaxConcurrentConnections);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentConnections);
        var maxConcurrentUpgradedConnections = settings.GetValue("MaxConcurrentUpgradedConnections", maxConcurrentConnections);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxConcurrentUpgradedConnections);
        var sessionLifetime = TimeSpan.FromMilliseconds(settings.GetValue("SessionLifetimeMs",
            (int)SpaceBattleServer.DefaultSessionLifetime.TotalMilliseconds));
        var maxSessionsPerPlayer = settings.GetValue("MaxSessionsPerPlayer",
            SpaceBattleServer.DefaultMaxSessionsPerPlayer);
        var closedBattleRetention = TimeSpan.FromMilliseconds(settings.GetValue("ClosedBattleRetentionMs",
            (int)BattleScheduler.DefaultClosedBattleRetention.TotalMilliseconds));
        var maxClosedBattles = settings.GetValue("MaxClosedBattles", BattleScheduler.DefaultMaxClosedBattles);
        var clock = timeProvider ?? TimeProvider.System;

        builder.WebHost.ConfigureKestrel(options =>
        {
            options.Limits.MaxConcurrentConnections = maxConcurrentConnections;
            options.Limits.MaxConcurrentUpgradedConnections = maxConcurrentUpgradedConnections;
            options.Listen(address, port, listener =>
            {
                if (settings["CertificatePath"] is { Length: > 0 } path)
                    listener.UseHttps(path, settings["CertificatePassword"]);
            });
        });

        var server = new SpaceBattleServer(
            timeProvider: clock,
            sessionLifetime: sessionLifetime,
            maxSessionsPerPlayer: maxSessionsPerPlayer);
        builder.Services.AddSingleton(server);
        var players = new Dictionary<int, string>();
        var users = settings.GetSection("Players").GetChildren().OrderBy(section => int.Parse(section.Key)).ToArray();
        if (users.Length == 0)
        {
            players.Add(server.RegisterPlayer("alice", ReadPassword(settings, "AlicePassword")).PlayerId, "alice");
            players.Add(server.RegisterPlayer("bob", ReadPassword(settings, "BobPassword")).PlayerId, "bob");
        }
        else
        {
            foreach (var user in users)
            {
                if (int.Parse(user.Key) != players.Count + 1 || string.IsNullOrWhiteSpace(user["Login"]))
                    throw new InvalidOperationException("Players must have a login and consecutive IDs starting at 1.");
                var account = server.RegisterPlayer(user["Login"]!, ReadPassword(user, "Password"));
                players.Add(account.PlayerId, account.Login);
            }
        }

        var migration = settings["DataDirectory"] is { Length: > 0 } ? new MigrationOptions(settings) : null;
        var sink = decorateSnapshots?.Invoke(snapshots) ?? snapshots;
        var battleParent = scopeParent ?? new BattleScopeParent();
        builder.Services.AddSingleton(_ => new BattleScheduler(workers, sink, replyTimeout ?? Timeout.InfiniteTimeSpan,
            clock, incomingCapacity, battleParent, closedBattleRetention, maxClosedBattles));
        if (migration is not null)
        {
            var description = ServerDescription.Create(migration.Node, workers, incomingCapacity, replyTimeout);
            builder.Services.AddSingleton(services => new BattleMigration(migration, description, services.GetRequiredService<BattleScheduler>(),
                snapshots, players, collisionStrategies, services.GetRequiredService<ILogger<BattleMigration>>()));
            builder.Services.AddHostedService(services => services.GetRequiredService<BattleMigration>());
        }

        var app = builder.Build();
        var scheduler = app.Services.GetRequiredService<BattleScheduler>();
        BattleMigration? service;
        try
        {
            service = app.Services.GetService<BattleMigration>();
            service?.LoadAsync().GetAwaiter().GetResult();
        }
        catch
        {
            app.DisposeAsync().AsTask().GetAwaiter().GetResult();
            throw;
        }
        if (service is not null)
        {
            scheduler.Receiver.UseDurableAdmission(service.ReceiveAsync);
            app.MapMigration(migration!, service, incomingCapacity, replyTimeout);
        }

        if (settings.GetValue("Demo", service is null))
        {
            var initial = new BattleConfig
            {
                Width = 20,
                Height = 20,
                InitialShips = [
                    new(10, 1, new(2, 2), 0, Fuel: 10, Rockets: 3),
                    new(20, 2, new(10, 2), Math.PI, Fuel: 10, Rockets: 3)
                ]
            };
            if (service is null)
                scheduler.StartBattle(1, 1, 2, new Battle(battleParent, initial));
            else
            {
                var demoId = (migration!.Node << MigrationOptions.LocalIdBits) + 1;
                if (!service.IsRegistered(demoId))
                    service.CreateAsync(demoId, new StartBattleRequest(1, 2, initial), incomingCapacity, replyTimeout)
                        .GetAwaiter().GetResult();
            }
        }

        app.UseWebSockets();
        app.MapPost("/sessions", (LoginRequest request) => Login(server, request));
        app.MapDelete("/sessions", (HttpContext context) => RevokeSession(server, context));
        app.MapBattleAgents(server, scheduler, snapshots, service is null ? null : service.GetReconnectAddress);
        return app;
    }

    private static TimeSpan? ParseReplyTimeout(int? timeoutMs)
    {
        if (timeoutMs is null)
            return BattleScheduler.DefaultReplyTimeout;
        if (timeoutMs == Timeout.Infinite)
            return null;
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(timeoutMs.Value, "ReplyTimeoutMs");
        return TimeSpan.FromMilliseconds(timeoutMs.Value);
    }

    private static string ReadPassword(IConfiguration settings, string key)
    {
        var password = settings[key];
        if (string.IsNullOrWhiteSpace(password))
            throw new InvalidOperationException($"Set BattleServer__{key} before starting the server.");
        return password;
    }

    private static IResult Login(SpaceBattleServer server, LoginRequest request)
    {
        if (string.IsNullOrEmpty(request.Login) || string.IsNullOrEmpty(request.Password))
            return Results.BadRequest();

        try
        {
            return Results.Ok(server.Login(request.Login, request.Password));
        }
        catch (UnauthorizedAccessException)
        {
            return Results.Unauthorized();
        }
    }

    private static IResult RevokeSession(SpaceBattleServer server, HttpContext context) =>
        AuthenticationHeaderValue.TryParse(context.Request.Headers.Authorization, out var header)
        && header.Scheme.Equals("Bearer", StringComparison.OrdinalIgnoreCase)
        && Guid.TryParse(header.Parameter, out var token)
        && server.RevokeSession(token)
            ? Results.NoContent()
            : Results.Unauthorized();

    private static IReadOnlyDictionary<string, CollisionStrategyRegistration>? ToVersioned(
        IReadOnlyDictionary<string, Func<IReadOnlyList<Ship>, ICommand>>? strategies) =>
        strategies?.ToDictionary(
            entry => entry.Key,
            entry => new CollisionStrategyRegistration("1", entry.Value),
            StringComparer.Ordinal);

    private sealed record LoginRequest(string Login, string Password);
}
