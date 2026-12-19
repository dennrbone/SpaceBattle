using System.Net;
using System.Net.Http.Json;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class ServerApplicationTests
{
    [Fact]
    public async Task ConfiguredServerStartsAuthenticatesAgentsAndDisposesItsScheduler()
    {
        var alicePassword = Guid.NewGuid().ToString();
        var bobPassword = Guid.NewGuid().ToString();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var app = Program.Build([
            "--BattleServer:Address=127.0.0.1", "--BattleServer:Port=0", "--BattleServer:Workers=2",
            "--BattleServer:IncomingCapacity=1", "--BattleServer:OutgoingCapacity=3",
            $"--BattleServer:AlicePassword={alicePassword}", $"--BattleServer:BobPassword={bobPassword}"]);
        var scheduler = app.Services.GetRequiredService<BattleScheduler>();
        try
        {
            await app.StartAsync(token);
            Assert.Equal(2, scheduler.GetWorkerLoads().Count);
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(app.Urls.Single()) };
            using var bad = await http.PostAsJsonAsync("/sessions", new { login = "", password = "" }, token);
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
            using var denied = await http.PostAsJsonAsync("/sessions", new { login = "alice", password = bobPassword }, token);
            Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
            using var a = await Connect("alice", alicePassword);
            using var b = await Connect("bob", bobPassword);
            await Task.WhenAll(Snapshot(a, token), Snapshot(b, token));
            await app.StopAsync(token);
            await Assert.ThrowsAsync<WebSocketException>(async () => await a.ReceiveAsync(new byte[64].AsMemory(), token));

            async Task<ClientWebSocket> Connect(string login, string password)
            {
                using var response = await http.PostAsJsonAsync("/sessions", new { login, password }, token);
                response.EnsureSuccessStatusCode();
                var session = (await response.Content.ReadFromJsonAsync<AuthSession>(token))!;
                Assert.Equal(login, session.Login);
                var socket = new ClientWebSocket();
                socket.Options.Proxy = null;
                socket.Options.SetRequestHeader("Authorization", $"Bearer {session.Token}");
                await socket.ConnectAsync(new UriBuilder(http.BaseAddress!) { Scheme = "ws", Path = "/ws/battles/1" }.Uri, token);
                return socket;
            }
        }
        finally
        {
            await app.DisposeAsync();
        }
        Assert.Throws<ObjectDisposedException>(() => scheduler.AddWorker());
    }

    [Fact]
    public async Task EntryPointRequiresConfiguredCredentials()
    {
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await Program.Main(["--BattleServer:AlicePassword=test-only-value", "--BattleServer:BobPassword="]));
        Assert.Contains("BattleServer__BobPassword", failure.Message);
    }

    private static async Task Snapshot(ClientWebSocket socket, CancellationToken token)
    {
        var buffer = new byte[4096];
        var frame = await socket.ReceiveAsync(buffer.AsMemory(), token);
        Assert.True(frame.EndOfMessage);
        using var json = JsonDocument.Parse(buffer.AsMemory(0, frame.Count));
        Assert.Equal("battleSnapshot", json.RootElement.GetProperty("type").GetString());
        Assert.Equal(0, json.RootElement.GetProperty("step").GetInt32());
    }
}
