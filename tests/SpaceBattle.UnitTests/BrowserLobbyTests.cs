using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using SpaceBattle.Core;
using SpaceBattle.Server;
using static SpaceBattle.UnitTests.MatchmakingAndServerTests;

namespace SpaceBattle.UnitTests;

public sealed class BrowserLobbyTests
{
    private const string Idle = """
        using System.Collections.Generic;
        using SpaceBattle.Core;
        public sealed class IdleAgent : IPlayerProgram
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) => [];
        }
        """;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter() }
    };

    [Fact]
    public async Task BrowserLifecycleProtectsAgentsAndBattlesAndReopensTheSavedResult()
    {
        await using var test = new BrowserHost();
        await test.App.StartAsync();
        using var first = test.Client();
        using var second = test.Client();
        using var anonymous = test.Client();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/lobby")).StatusCode);

        using var noHeader = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = first.BaseAddress };
        Assert.Equal(HttpStatusCode.BadRequest, (await noHeader.PostAsJsonAsync("/api/register", Credentials("alpha"))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await first.PostAsJsonAsync("/api/register", Credentials(" "))).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await first.PostAsJsonAsync("/api/login", Credentials(""))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.PostAsJsonAsync("/api/login", Credentials("missing"))).StatusCode);
        var cookie = await RegisterAndLogin(first, "alpha");
        await RegisterAndLogin(second, "beta");
        Assert.Equal(HttpStatusCode.Conflict, (await first.PostAsJsonAsync("/api/register", Credentials("alpha"))).StatusCode);

        var browser = test.App.Services.GetRequiredService<BrowserLobby>();
        var alpha = browser.Login("alpha", "pw");
        var beta = browser.Login("beta", "pw");
        var rejected = browser.Upload(alpha, "not a C# program");
        Assert.Equal(ProgramStatus.Rejected, rejected.Status);
        Assert.NotEmpty(rejected.RejectionReasons);
        Assert.Equal(HttpStatusCode.BadRequest, (await first.PostAsJsonAsync("/api/programs", new { source = " " })).StatusCode);
        var one = browser.Upload(alpha, ValidFireProgram);
        var two = browser.Upload(beta, Idle);

        Assert.Equal(HttpStatusCode.Conflict, (await Apply(first, two.VersionId)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await Apply(first, one.VersionId, "missing")).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await first.PostAsJsonAsync("/api/participation", new
        {
            programVersionId = one.VersionId, ruleSetIds = (string[]?)null
        })).StatusCode);
        var initial = await Read<LobbyView>(first, "/api/lobby");
        Assert.False(initial.Participating);
        Assert.Equal(2, initial.Rules.Length);
        Assert.Equal(2, initial.Programs.Length);
        Assert.Empty(initial.Battles);

        Assert.Equal(HttpStatusCode.NoContent, (await Apply(first, one.VersionId)).StatusCode);
        Assert.True((await Read<LobbyView>(first, "/api/lobby")).Participating);
        Assert.Equal(HttpStatusCode.Conflict, (await Apply(first, one.VersionId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await first.PostAsync("/api/participation/cancel", null)).StatusCode);
        Assert.False((await Read<LobbyView>(first, "/api/lobby")).Participating);
        Assert.Equal(HttpStatusCode.NoContent, (await Apply(first, one.VersionId)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Apply(second, two.VersionId)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/battles/1/events")).StatusCode);

        var listed = await Read<LobbyView>(first, "/api/lobby");
        Assert.False(listed.Participating);
        var battle = Assert.Single(listed.Battles);
        var id = battle.BattleId;
        Assert.Equal("alpha", battle.Player1.Login);
        Assert.Equal(id, (await Read<BrowserBattle>(second, $"/api/battles/{id}")).BattleId);
        using var spectator = test.Client();
        await RegisterAndLogin(spectator, "spectator");
        Assert.Empty((await Read<LobbyView>(spectator, "/api/lobby")).Battles);
        Assert.Equal(HttpStatusCode.NotFound, (await spectator.GetAsync($"/api/battles/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await spectator.GetAsync($"/api/battles/{id}/events")).StatusCode);

        await using (var firstFeed = await GetFeed(first, id))
        {
            var frame = await firstFeed.Next();
            Assert.True(frame.Initial);
            Assert.NotNull(frame.Snapshot);
            Assert.Contains(frame.Events, item => item.Kind == BattleEventKind.BattleStarted);
            using var timeout = new CancellationTokenSource(ServerQueueTests.Timeout);
            await using var secondFeed = await GetFeed(second, id);
            var reconnected = await secondFeed.Next(timeout.Token);
            Assert.True(reconnected.Initial);
            Assert.True(reconnected.Snapshot!.Step >= frame.Snapshot.Step);
            var sawUpdate = false;
            while (frame.Result is null)
            {
                frame = await firstFeed.Next(timeout.Token);
                Assert.Equal(id, frame.BattleId);
                sawUpdate |= frame.Snapshot is not null;
            }
            Assert.True(sawUpdate);
            Assert.Equal(BattleStatus.Draw, frame.Result.Outcome);
            Assert.Equal(100, frame.Result.Statistics.Steps);
            Assert.Equal(8, frame.Result.Statistics.RocketsFired);
            await using var completed = await GetFeed(first, id);
            var reopened = await completed.Next(timeout.Token);
            Assert.True(reopened.Initial);
            Assert.Equal(100, reopened.Snapshot!.Step);
            Assert.Equal(frame.Result, reopened.Result);
            Assert.Null(await completed.Reader.ReadLineAsync(timeout.Token));
        }

        Assert.Equal(HttpStatusCode.NoContent, (await first.PostAsync("/api/logout", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await first.GetAsync("/api/lobby")).StatusCode);
        using var revoked = new HttpRequestMessage(HttpMethod.Get, "/api/lobby");
        revoked.Headers.Add("Cookie", cookie.Split(';')[0]);
        Assert.Equal(HttpStatusCode.Unauthorized, (await noHeader.SendAsync(revoked)).StatusCode);
    }

    [Fact]
    public async Task DeclineKeepsEntriesActiveAndReadmissionAllowsThePairToAccept()
    {
        await using var test = new BrowserHost();
        await test.App.StartAsync();
        var core = test.App.Services.GetRequiredService<SpaceBattleServer>();
        core.RegisterPlayer("low", "pw", initialRating: 200);
        core.RegisterPlayer("high", "pw");
        using var low = test.Client();
        using var high = test.Client();
        Assert.Equal(HttpStatusCode.NoContent, (await low.PostAsJsonAsync("/api/login", Credentials("low"))).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await high.PostAsJsonAsync("/api/login", Credentials("high"))).StatusCode);
        var lowProgram = await SelectAgent(low, "patrol");
        var highProgram = await SelectAgent(high, "assault");
        Assert.Equal(HttpStatusCode.NoContent, (await Apply(low, lowProgram.VersionId, "league")).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Apply(high, highProgram.VersionId, "league")).StatusCode);
        var offer = Assert.IsType<BattleProposal>((await Read<LobbyView>(low, "/api/lobby")).Proposal);

        Assert.Equal(HttpStatusCode.NoContent, (await Decide(high, offer.ProposalId, false)).StatusCode);
        var searching = await Read<LobbyView>(low, "/api/lobby");
        Assert.True(searching.Participating);
        Assert.Null(searching.Proposal);
        Assert.Equal(HttpStatusCode.NoContent, (await high.PostAsync("/api/participation/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await Apply(high, highProgram.VersionId, "league")).StatusCode);
        var next = Assert.IsType<BattleProposal>((await Read<LobbyView>(low, "/api/lobby")).Proposal);
        Assert.NotEqual(offer.ProposalId, next.ProposalId);

        Assert.Equal(HttpStatusCode.NoContent, (await Decide(low, next.ProposalId, true)).StatusCode);
        Assert.True((await Read<LobbyView>(high, "/api/lobby")).Proposal!.Player1Accepted);
        Assert.Equal(HttpStatusCode.NoContent, (await Decide(high, next.ProposalId, true)).StatusCode);
        var matched = await Read<LobbyView>(high, "/api/lobby");
        Assert.False(matched.Participating);
        Assert.Equal("league", Assert.Single(matched.Battles).RuleSetId);
        Assert.Null(matched.Proposal);
    }

    [Fact]
    public void ReleasingAProposalMatchesBothWaitingPairsAndPlayersCanEnterAgain()
    {
        var core = new SpaceBattleServer();
        using var server = new BattleServer();
        var browser = new BrowserLobby(core, server, new ServerOptions(), NullLogger<BrowserLobby>.Instance);
        var a = AddAgent(core, browser, "a", 200);
        var b = AddAgent(core, browser, "b");
        var c = AddAgent(core, browser, "c", 200);
        var d = AddAgent(core, browser, "d");
        browser.Apply(a.Session, ["league"], a.Program.VersionId);
        browser.Apply(b.Session, ["duel", "league"], b.Program.VersionId);
        browser.Apply(c.Session, ["league"], c.Program.VersionId);
        browser.Apply(d.Session, ["duel"], d.Program.VersionId);
        var proposal = Assert.IsType<BattleProposal>(browser.Read(a.Session).Proposal);

        browser.Decide(a.Session, proposal.ProposalId, accept: false);

        var first = Assert.Single(browser.Read(a.Session).Battles);
        var second = Assert.Single(browser.Read(b.Session).Battles);
        Assert.Equal(c.Session.PlayerId, first.Player2.PlayerId);
        Assert.Equal(d.Session.PlayerId, second.Player2.PlayerId);
        Assert.NotEqual(first.BattleId, second.BattleId);
        browser.Apply(a.Session, ["duel"], a.Program.VersionId);
        browser.Apply(b.Session, ["duel"], b.Program.VersionId);
        var rematch = browser.Read(a.Session).Battles;
        Assert.Equal(2, rematch.Length);
        Assert.Equal(first.BattleId, rematch[0].BattleId);
        Assert.Equal(b.Session.PlayerId, rematch[1].Player2.PlayerId);
    }

    [Fact]
    public async Task AssignedBattleReportsWaitingAndSlowFeedCanResumeFromAnAuthoritativeSnapshot()
    {
        var core = new SpaceBattleServer();
        using var server = new BattleServer();
        var browser = new BrowserLobby(core, server, new ServerOptions { WebTurnMilliseconds = 1_000 },
            NullLogger<BrowserLobby>.Instance);
        var first = AddAgent(core, browser, "first");
        var second = AddAgent(core, browser, "second");

        using var timeout = new CancellationTokenSource(ServerQueueTests.Timeout);
        await using var feed = browser.Observe(1).GetAsyncEnumerator(timeout.Token);
        ValueTask<bool> initialMove;
        lock (core)
        {
            browser.Apply(first.Session, ["duel"], first.Program.VersionId);
            browser.Apply(second.Session, ["duel"], second.Program.VersionId);
            var waiting = Assert.IsAssignableFrom<IStatusCodeHttpResult>(browser.OpenFeed(first.Session, 1));
            Assert.Equal(409, waiting.StatusCode);

            core.StartBattle(1);
            initialMove = feed.MoveNextAsync();
            Assert.True(initialMove.IsCompletedSuccessfully);
            Assert.Equal(0, feed.Current.Snapshot!.Step);
            for (var index = 0; index < 35; index++)
                core.ExecuteBattleTurn(1);
        }
        Assert.True(await initialMove);

        for (var step = 1; step <= 32; step++)
        {
            Assert.True(await feed.MoveNextAsync());
            Assert.Equal(step, feed.Current.Snapshot!.Step);
        }
        Assert.False(await feed.MoveNextAsync());

        await using var resumed = browser.Observe(1).GetAsyncEnumerator(timeout.Token);
        Assert.True(await resumed.MoveNextAsync());
        Assert.True(resumed.Current.Initial);
        Assert.True(resumed.Current.Snapshot!.Step >= 35);
        Assert.Contains(resumed.Current.Events, item => item.Kind == BattleEventKind.MeteoriteSpawned);
    }

    [Fact]
    public void FailedSchedulingIsReportedOnTheAssignedBattle()
    {
        var core = new SpaceBattleServer();
        using var server = new BattleServer();
        var browser = new BrowserLobby(core, server, new ServerOptions(), NullLogger<BrowserLobby>.Instance);
        var first = AddAgent(core, browser, "first");
        var second = AddAgent(core, browser, "second");
        server.Dispose();

        browser.Apply(first.Session, ["duel"], first.Program.VersionId);
        browser.Apply(second.Session, ["duel"], second.Program.VersionId);

        var battle = Assert.Single(browser.Read(first.Session).Battles);
        Assert.Equal(AssignedBattleState.Assigned, battle.State);
        Assert.NotNull(battle.Error);
    }

    [Fact]
    public void AgentCannotIssueOrdersAsItsOpponentAndTurnLimitRecordsADraw()
    {
        var core = new SpaceBattleServer(runtime: new IdentityMismatchRuntime());
        var duel = CreateDuelRule("duel");
        core.RegisterRuleSet(duel with
        {
            CreateBattleConfig = (first, second) => duel.CreateBattleConfig(first, second) with { TurnLimit = 1 }
        });
        var first = core.Login(core.RegisterPlayer("first", "pw").Login, "pw");
        var second = core.Login(core.RegisterPlayer("second", "pw").Login, "pw");
        foreach (var session in new[] { first, second })
        {
            Assert.Equal(ProgramStatus.Admitted, core.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, "").Status);
            core.SelectRules(session, ["duel"]);
            core.ActivateParticipation(session);
        }
        var assigned = core.RunMatchmaking().Battle!;
        core.StartBattle(assigned.BattleId);
        var result = core.RunBattleToCompletion(assigned.BattleId);
        Assert.Equal(1, result.Statistics.RejectedOrders);
        Assert.Equal(0, result.Statistics.ExecutedOrders);
        Assert.Equal(BattleStatus.Draw, result.Outcome);
        Assert.Throws<ArgumentOutOfRangeException>("TurnLimit", () => new Battle(new BattleConfig { TurnLimit = 0 }));
    }

    private sealed class IdentityMismatchRuntime : IProgramRuntime
    {
        private int launchCount;
        public IReadOnlySet<string> SupportedLanguages { get; } = new HashSet<string> { CSharpProgramRuntime.DefaultLanguage };

        public ProgramLaunchResult Launch(string language, string sourceCode) =>
            ProgramLaunchResult.Success(new Session(ReturnInvalidIdentity: ++launchCount == 3));

        private sealed record Session(bool ReturnInvalidIdentity) : IPlayerProgramSession
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) =>
                ReturnInvalidIdentity ? [BattleOrder.Move(2, 20)] : [];

            public void Dispose() { }
        }
    }

    private static (AuthSession Session, ProgramView Program) AddAgent(SpaceBattleServer core, BrowserLobby browser,
        string login, int rating = 1000)
    {
        core.RegisterPlayer(login, "pw", initialRating: rating);
        var session = browser.Login(login, "pw");
        return (session, browser.Upload(session, Idle));
    }

    private static object Credentials(string login) => new { login, password = "pw" };

    private static async Task<string> RegisterAndLogin(HttpClient client, string name)
    {
        Assert.Equal(HttpStatusCode.OK, (await client.PostAsJsonAsync("/api/register", Credentials(name))).StatusCode);
        using var response = await client.PostAsJsonAsync("/api/login", Credentials(name));
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
        var cookie = Assert.Single(response.Headers.GetValues("Set-Cookie"));
        Assert.Contains("httponly", cookie, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("samesite=strict", cookie, StringComparison.OrdinalIgnoreCase);
        return cookie;
    }

    private static async Task<ProgramView> SelectAgent(HttpClient client, string agent) =>
        (await (await client.PostAsJsonAsync("/api/programs", new { agent })).Content.ReadFromJsonAsync<ProgramView>(Json))!;

    [Fact]
    public async Task TextRulesAreValidatedAndEquivalentSettingsMatch()
    {
        await using var test = new BrowserHost();
        await test.App.StartAsync();
        using var first = test.Client();
        using var second = test.Client();
        await RegisterAndLogin(first, "text-one");
        await RegisterAndLogin(second, "text-two");
        Assert.Equal(HttpStatusCode.NotFound, (await first.PostAsJsonAsync("/api/programs", new { agent = "unknown" })).StatusCode);
        var one = await SelectAgent(first, "endurance");
        var two = await SelectAgent(second, "interceptor");
        Assert.Equal(ProgramStatus.Admitted, one.Status);
        Assert.Equal(ProgramStatus.Admitted, two.Status);

        Task<HttpResponseMessage> ApplyText(HttpClient client, int version, string rulesText) =>
            client.PostAsJsonAsync("/api/participation", new { programVersionId = version, rulesText });

        foreach (var invalid in new[]
        {
            "movement = Commands.FireRocket",
            "movement = Commands.Move\nmovementFuelCost = -1",
            "movement = Commands.Move\nmaxFuelTransfer = 0",
            "movement = Commands.Move\nshipCollision = 999",
            "movement = Commands.Move\nunknown = 1",
            "movement = Commands.Move\nmovementFuelCost = invalid",
            "movement Commands.Move",
            "movement = Commands.Move\nmovement = Commands.Move"
        })
            Assert.Equal(HttpStatusCode.BadRequest, (await ApplyText(first, one.VersionId, invalid)).StatusCode);

        const string movement = "movement = Commands.CheckFuel, Commands.BurnFuel, Commands.Move";
        const string extra = "shipCollision=Bounce\nrefuelEnabled=true\nmaxFuelTransfer=3\nallowDeclineOnRatingGap=true";
        Assert.Equal(HttpStatusCode.NoContent, (await ApplyText(first, one.VersionId, movement + "\nmovementFuelCost=1\n" + extra)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ApplyText(second, two.VersionId, movement + "\nmovementFuelCost=2\n" + extra)).StatusCode);
        Assert.Empty((await Read<LobbyView>(first, "/api/lobby")).Battles);
        Assert.Equal(HttpStatusCode.NoContent, (await second.PostAsync("/api/participation/cancel", null)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await ApplyText(second, two.VersionId, extra + "\n\nmovementFuelCost = 1\r\n" + movement)).StatusCode);
        Assert.Equal(Assert.Single((await Read<LobbyView>(first, "/api/lobby")).Battles).BattleId,
            Assert.Single((await Read<LobbyView>(second, "/api/lobby")).Battles).BattleId);
    }

    private static Task<HttpResponseMessage> Apply(HttpClient client, int version, string rule = "duel") =>
        client.PostAsJsonAsync("/api/participation", new { programVersionId = version, ruleSetIds = new[] { rule } });

    private static Task<HttpResponseMessage> Decide(HttpClient client, int proposal, bool accept) =>
        client.PostAsJsonAsync($"/api/proposals/{proposal}", new { accept });

    private static async Task<T> Read<T>(HttpClient client, string path) =>
        (await client.GetFromJsonAsync<T>(path, Json))!;

    private static async Task<Feed> GetFeed(HttpClient client, int id)
    {
        using var timeout = new CancellationTokenSource(ServerQueueTests.Timeout);
        while (true)
        {
            var response = await client.GetAsync($"/api/battles/{id}/events", HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (response.IsSuccessStatusCode)
                return new Feed(response, new StreamReader(await response.Content.ReadAsStreamAsync(timeout.Token)));

            Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
            response.Dispose();
            await Task.Delay(10, timeout.Token);
        }
    }

    private sealed class Feed(HttpResponseMessage response, StreamReader reader) : IAsyncDisposable
    {
        public StreamReader Reader { get; } = reader;

        internal async Task<BattleFrame> Next(CancellationToken token = default)
        {
            Assert.Equal("event: battle", await Reader.ReadLineAsync(token));
            var data = await Reader.ReadLineAsync(token);
            Assert.NotNull(data);
            Assert.StartsWith("data: ", data);
            Assert.Equal("", await Reader.ReadLineAsync(token));
            return JsonSerializer.Deserialize<BattleFrame>(data[6..], Json)!;
        }

        public ValueTask DisposeAsync()
        {
            Reader.Dispose();
            response.Dispose();
            return ValueTask.CompletedTask;
        }
    }

    private sealed class BrowserHost : IAsyncDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("spacebattle-web-tests-");
        public WebApplication App { get; }

        internal BrowserHost() => App = Program.CreateApplication(
        [
            "--SpaceBattle:Url=http://127.0.0.1:0",
            "--SpaceBattle:SnapshotPath=" + Path.Combine(directory.FullName, "state.json"),
            "--SpaceBattle:WebTurnMilliseconds=25", "--Logging:LogLevel:Default=Warning"
        ]);

        internal HttpClient Client()
        {
            var client = new HttpClient(new HttpClientHandler { UseProxy = false }) { BaseAddress = new Uri(App.Urls.Single()) };
            client.DefaultRequestHeaders.Add("X-SpaceBattle", "1");
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            await App.StopAsync();
            await App.DisposeAsync();
            directory.Delete(recursive: true);
        }
    }
}
