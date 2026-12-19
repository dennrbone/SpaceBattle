using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

internal sealed class MigrationCluster : IAsyncDisposable
{
    internal const int Node1FirstBattle = (1 << 20) + 1;
    internal const string Alice = "migration-alice-password";
    internal const string Bob = "migration-bob-password";

    private readonly string directory = Path.Combine(Path.GetTempPath(), $"spacebattle-migration-{Guid.NewGuid():N}");
    private readonly CancellationTokenSource deadline = new(TimeSpan.FromSeconds(90));
    private readonly Relay[] relays;
    internal Node A { get; }
    internal Node B { get; }
    internal CancellationToken Token => deadline.Token;

    private MigrationCluster(int capacity)
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        using var second = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        second.Start();
        A = new Node(0, ((IPEndPoint)first.LocalEndpoint).Port, Path.Combine(directory, "a"), capacity, Token);
        B = new Node(1, ((IPEndPoint)second.LocalEndpoint).Port, Path.Combine(directory, "b"), capacity, Token);
        relays = [new(A.Origin), new(B.Origin)];
    }

    internal static async Task<MigrationCluster> StartAsync(int capacity = 2, bool sourceDemo = false)
    {
        var cluster = new MigrationCluster(capacity);
        try
        {
            await Task.WhenAll(cluster.relays.Select(relay => relay.StartAsync(cluster.Token)));
            cluster.A.Peer = cluster.relays[1].Address;
            cluster.A.PeerAgent = cluster.B.Origin;
            cluster.B.Peer = cluster.relays[0].Address;
            cluster.B.PeerAgent = cluster.A.Origin;
            await Task.WhenAll(cluster.A.StartAsync(sourceDemo), cluster.B.StartAsync());
            return cluster;
        }
        catch
        {
            await cluster.DisposeAsync();
            throw;
        }
    }

    internal void InterceptTarget(Node target, Func<PeerCall, Task<bool>> intercept) =>
        relays[target.Id].Intercept = intercept;

    public async ValueTask DisposeAsync()
    {
        try
        {
            await Task.WhenAll(A.DisposeAsync().AsTask(), B.DisposeAsync().AsTask());
            foreach (var relay in relays)
                await relay.DisposeAsync();
        }
        finally
        {
            deadline.Dispose();
            if (Directory.Exists(directory))
                Directory.Delete(directory, recursive: true);
        }
    }

    internal sealed class Node : IAsyncDisposable
    {
        private const string LinkToken = "migration-test-peer-link-secret-value";
        private readonly string managementToken = Guid.NewGuid().ToString("N");
        private readonly ConcurrentQueue<string> output = new();
        private readonly int incomingCapacity;
        private readonly CancellationToken token;
        private Process? process;

        internal Node(int id, int port, string directory, int capacity, CancellationToken token)
        {
            Id = id;
            Origin = new Uri($"http://127.0.0.1:{port}");
            Directory = directory;
            incomingCapacity = capacity;
            this.token = token;
            Http = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = Origin };
        }

        internal int Id { get; }
        internal Uri Origin { get; }
        internal Uri? Peer { get; set; }
        internal Uri? PeerAgent { get; set; }
        internal string Directory { get; }
        internal HttpClient Http { get; }

        internal async Task StartAsync(bool demo = false, string? publicationMarker = null)
        {
            var assembly = publicationMarker is null ? "SpaceBattle.Server.dll" : "SpaceBattle.UnitTests.dll";
            var serverAssembly = Path.Combine(AppContext.BaseDirectory, assembly);
            var dotnet = Environment.GetEnvironmentVariable("DOTNET_HOST_PATH") ??
                (Path.GetFileNameWithoutExtension(Environment.ProcessPath) == "dotnet" ? Environment.ProcessPath! : "dotnet");
            var start = new ProcessStartInfo(dotnet)
            {
                RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false,
                WorkingDirectory = AppContext.BaseDirectory
            };
            start.ArgumentList.Add(serverAssembly);
            if (publicationMarker is not null)
                start.ArgumentList.Add(publicationMarker);
            foreach (var argument in new[]
            {
                $"--BattleServer:Port={Origin.Port}", $"--BattleServer:Demo={demo}", $"--BattleServer:DataDirectory={Directory}",
                $"--BattleServer:NodeId={Id}", $"--BattleServer:ManagementToken={managementToken}",
                $"--BattleServer:AlicePassword={Alice}", $"--BattleServer:BobPassword={Bob}",
                $"--BattleServer:Peers:{1 - Id}:Token={LinkToken}", $"--BattleServer:Peers:{1 - Id}:Address={Peer}",
                $"--BattleServer:Peers:{1 - Id}:AgentAddress={PeerAgent}", $"--BattleServer:IncomingCapacity={incomingCapacity}", "--BattleServer:Workers=2", "--BattleServer:PeerTimeoutMs=6000",
                "--Logging:LogLevel:Default=Warning"
            })
                start.ArgumentList.Add(argument);

            process = Process.Start(start) ?? throw new InvalidOperationException("The child server did not start.");
            process.OutputDataReceived += (_, args) => Record(args.Data);
            process.ErrorDataReceived += (_, args) => Record(args.Data);
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            while (!process.HasExited)
            {
                try
                {
                    using var response = await Http.GetAsync("/", timeout.Token);
                    return;
                }
                catch (HttpRequestException)
                {
                    await Task.Delay(20, timeout.Token);
                }
            }

            process.WaitForExit();
            throw new InvalidOperationException($"Server {Id} exited with code {process.ExitCode}.\n{string.Join('\n', output)}");
        }

        private void Record(string? line)
        {
            if (line is null)
                return;
            output.Enqueue(line);
            if (output.Count > 80)
                output.TryDequeue(out _);
        }

        internal async Task CrashAsync()
        {
            if (process is not { } child)
                return;
            if (!child.HasExited)
                child.Kill();
            await child.WaitForExitAsync();
            child.Dispose();
            process = null;
        }

        internal async Task CreateAsync(int battleId, BattleConfig? config = null)
        {
            config ??= new BattleConfig
            {
                Width = 60,
                Height = 50,
                MovementFuelCost = 2,
                ShipCollisionBehavior = ShipCollisionBehavior.Bounce,
                InitialShips = [new(10, 1, new(5, 5), 0, 40), new(20, 2, new(55, 45), Math.PI, 40)]
            };
            using var response = await ControlAsync(battleId, "", new { player1Id = 1, player2Id = 2, config });
            response.EnsureSuccessStatusCode();
        }

        internal async Task<GameState> CheckpointAsync(int id) => (await CheckpointWithBytesAsync(id)).State;

        internal async Task<(GameState State, long BytesWritten)> CheckpointWithBytesAsync(int id)
        {
            using var response = await ControlAsync(id, "/save");
            response.EnsureSuccessStatusCode();
            var written = long.Parse(response.Headers.GetValues("X-SpaceBattle-Written-Bytes").Single(),
                System.Globalization.CultureInfo.InvariantCulture);
            return ((await response.Content.ReadFromJsonAsync<GameState>(GameState.Json, token))!, written);
        }

        internal async Task WaitForLogAsync(string message)
        {
            while (!output.Any(line => line.Contains(message, StringComparison.Ordinal)))
                await Task.Delay(10, token);
        }

        internal async Task<GameState> WaitForStepAsync(int id, int step)
        {
            while (true)
            {
                var state = await CheckpointAsync(id);
                if (state.Battle.Step >= step)
                    return state;
                await Task.Delay(5, token);
            }
        }

        internal async Task<JsonElement> MoveAsync(int id, Node target, Guid transferId)
        {
            using var response = await ControlAsync(id, "/transfer", new { target = target.Id, transferId });
            if (!response.IsSuccessStatusCode)
                throw new HttpRequestException($"Move returned {response.StatusCode}: {await response.Content.ReadAsStringAsync(token)}");
            return await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token);
        }

        internal async Task<string?> StatusAsync(int id, Guid transferId)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"/control/battles/{id}/transfers/{transferId}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", managementToken);
            using var response = await Http.SendAsync(request, token);
            if (response.StatusCode == HttpStatusCode.NotFound)
                return null;
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: token)).GetProperty("phase").GetString();
        }

        internal async Task<HttpResponseMessage> ControlAsync(int id, string operation, object? body = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"/control/battles/{id}{operation}");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", managementToken);
            if (body is not null)
                request.Content = JsonContent.Create(body, options: GameState.Json);
            return await Http.SendAsync(request, token);
        }

        internal async Task<AuthSession> LoginAsync(string login)
        {
            using var response = await Http.PostAsJsonAsync("/sessions",
                new { login, password = login == "alice" ? Alice : Bob }, token);
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<AuthSession>(cancellationToken: token))!;
        }

        internal async Task<Agent> ConnectAsync(int id, string login)
        {
            var session = await LoginAsync(login);
            var socket = new ClientWebSocket();
            try
            {
                socket.Options.Proxy = null;
                socket.Options.SetRequestHeader("Authorization", $"Bearer {session.Token}");
                await socket.ConnectAsync(new UriBuilder(Origin) { Scheme = "ws", Path = $"/ws/battles/{id}" }.Uri, token);
                return new Agent(id, socket, token);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        }

        internal async Task StopAsync()
        {
            if (process is { HasExited: false } child && !OperatingSystem.IsWindows())
            {
                // SIGTERM exercises the same shutdown path as the service manager.
                var start = new ProcessStartInfo("kill") { UseShellExecute = false };
                start.ArgumentList.Add("-TERM");
                start.ArgumentList.Add(child.Id.ToString(System.Globalization.CultureInfo.InvariantCulture));
                using var signal = Process.Start(start)!;
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(8));
                try
                {
                    await signal.WaitForExitAsync(timeout.Token);
                    if (signal.ExitCode == 0)
                        await child.WaitForExitAsync(timeout.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
            await CrashAsync();
        }

        public async ValueTask DisposeAsync()
        {
            await StopAsync();
            Http.Dispose();
        }
    }

    internal sealed class Agent(int id, ClientWebSocket socket, CancellationToken token) : IDisposable
    {
        private readonly List<JsonElement> queued = [];

        internal async Task<JsonElement> NextAsync(string type)
        {
            var index = queued.FindIndex(element => element.GetProperty("type").GetString() == type);
            if (index >= 0)
            {
                var message = queued[index];
                queued.RemoveAt(index);
                return message;
            }

            var buffer = new byte[4096];
            while (true)
            {
                using var payload = new MemoryStream();
                ValueWebSocketReceiveResult result;
                do
                {
                    result = await socket.ReceiveAsync(buffer.AsMemory(), token);
                    Assert.Equal(WebSocketMessageType.Text, result.MessageType);
                    payload.Write(buffer, 0, result.Count);
                } while (!result.EndOfMessage);

                var message = JsonSerializer.Deserialize<JsonElement>(payload.ToArray());
                if (message.GetProperty("type").GetString() == type)
                    return message;
                queued.Add(message);
            }
        }

        internal async Task<int> SnapshotAsync() => (await NextAsync("battleSnapshot")).GetProperty("step").GetInt32();

        internal async Task<string> ReplyAsync(int step, Guid messageId, params AgentOrder[] orders)
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(
                new { type = "orders", battleId = id, replyToStep = step, messageId, orders }, GameState.Json);
            await socket.SendAsync(data.AsMemory(), WebSocketMessageType.Text, true, token);
            var receipt = await NextAsync("ordersReceipt");
            Assert.Equal(messageId, receipt.GetProperty("messageId").GetGuid());
            return (receipt.TryGetProperty("reason", out var reason) ? reason : receipt.GetProperty("status")).GetString()!;
        }

        public void Dispose() => socket.Dispose();
    }

    private sealed class Relay(Uri target) : IAsyncDisposable
    {
        private readonly HttpClient http = new(new HttpClientHandler { UseProxy = false });
        private WebApplication? app;

        internal volatile Func<PeerCall, Task<bool>>? Intercept;
        internal Uri Address => new(app!.Urls.Single());

        internal async Task StartAsync(CancellationToken token)
        {
            var builder = WebApplication.CreateSlimBuilder();
            builder.Logging.ClearProviders();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            app = builder.Build();
            app.Run(async context =>
            {
                var call = new PeerCall(context, target, http);
                if (Intercept is { } handle && await handle(call))
                    return;
                using var response = await call.ForwardAsync();
                await call.RespondAsync(response);
            });
            await app.StartAsync(token);
        }

        public async ValueTask DisposeAsync()
        {
            if (app is not null)
            {
                await app.StopAsync();
                await app.DisposeAsync();
            }
            http.Dispose();
        }
    }

    internal sealed class PeerCall(HttpContext context, Uri target, HttpClient http)
    {
        internal string Operation => context.Request.Path.Value!.Split('/')[^1];
        internal int BattleId => int.Parse(context.Request.Path.Value!.Split('/')[3]);
        internal HttpContext Context => context;

        internal async Task<HttpResponseMessage> ForwardAsync(HttpContent? content = null)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, new Uri(target, context.Request.Path.Value));
            request.Headers.TryAddWithoutValidation("Authorization", context.Request.Headers.Authorization.ToString());
            request.Headers.TryAddWithoutValidation("X-SpaceBattle-Node", context.Request.Headers["X-SpaceBattle-Node"].ToString());
            request.Content = content ?? new StreamContent(context.Request.Body);
            if (content is null)
                request.Content.Headers.TryAddWithoutValidation("Content-Type", context.Request.ContentType);
            return await http.SendAsync(request);
        }

        internal async Task RespondAsync(HttpResponseMessage response)
        {
            context.Response.StatusCode = (int)response.StatusCode;
            context.Response.ContentType = response.Content.Headers.ContentType?.ToString();
            await response.Content.CopyToAsync(context.Response.Body, context.RequestAborted);
        }
    }
}
