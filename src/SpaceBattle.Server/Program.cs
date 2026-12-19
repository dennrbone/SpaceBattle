using System.Net;
using SpaceBattle.Core;
using SpaceBattle.WebSockets;

namespace SpaceBattle.Server;

public static class Program
{
    public static Task Main(string[] args) => Build(args).RunAsync();

    public static WebApplication Build(string[] args)
    {
        var builder = WebApplication.CreateBuilder(args);
        var settings = builder.Configuration.GetSection("BattleServer");
        var address = IPAddress.Parse(settings.GetValue("Address", "127.0.0.1"));
        var port = settings.GetValue("Port", 5080);
        var workers = settings.GetValue("Workers", 4);
        var incomingCapacity = settings.GetValue("IncomingCapacity", 2);
        var snapshots = new BattleAgentSnapshots(settings.GetValue("OutgoingCapacity", 8));
        builder.WebHost.ConfigureKestrel(options => options.Listen(address, port));

        var server = new SpaceBattleServer();
        var alice = server.RegisterPlayer("alice", ReadPassword(settings, "AlicePassword"));
        var bob = server.RegisterPlayer("bob", ReadPassword(settings, "BobPassword"));
        var battle = new Battle(new BattleConfig
        {
            Width = 20,
            Height = 20,
            InitialShips = [
                new(10, alice.PlayerId, new(2, 2), 0, Fuel: 10, Rockets: 3),
                new(20, bob.PlayerId, new(10, 2), Math.PI, Fuel: 10, Rockets: 3)
            ]
        });

        builder.Services.AddSingleton(_ => new BattleScheduler(workers, snapshots, pendingPacketCapacity: incomingCapacity));
        var app = builder.Build();
        var scheduler = app.Services.GetRequiredService<BattleScheduler>();
        scheduler.StartBattle(1, alice.PlayerId, bob.PlayerId, battle);
        app.UseWebSockets();
        app.MapPost("/sessions", (LoginRequest request) => Login(server, request));
        app.MapBattleAgents(server, scheduler, snapshots);
        return app;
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

    private sealed record LoginRequest(string Login, string Password);
}
