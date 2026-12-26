using System.Runtime.CompilerServices;
using System.Globalization;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed class BrowserLobby
{
    private static readonly RuleSet[] Rules =
    [
        new("duel", "Дуэль · уничтожение", (first, second) => Arena(first, second, ShipCollisionBehavior.Destroy)),
        new("league", "Лига · отскок и топливо",
            (first, second) => Arena(first, second, ShipCollisionBehavior.Bounce) with
            {
                MovementFuelCost = 1,
                RefuelEnabled = true,
                MaxFuelTransfer = 3
            }, AllowDeclineOnRatingGap: true)
    ];

    private const int TurnLimit = 100;
    private readonly SpaceBattleServer lobby;
    private readonly BattleServer server;
    private readonly TimeSpan turnInterval;
    private readonly ILogger<BrowserLobby> logger;
    private readonly Dictionary<int, Task<BattleFinish>> matches = [];
    private readonly HashSet<string> customRules = new(StringComparer.Ordinal);

    public BrowserLobby(SpaceBattleServer lobby, BattleServer server, ServerOptions options, ILogger<BrowserLobby> logger)
    {
        this.lobby = lobby;
        this.server = server;
        this.logger = logger;
        turnInterval = TimeSpan.FromMilliseconds(options.WebTurnMilliseconds);
        foreach (var rule in Rules)
            lobby.RegisterRuleSet(rule);
    }

    internal PlayerAccount Register(string login, string password)
    {
        lock (lobby)
            return lobby.RegisterPlayer(login, password);
    }

    internal AuthSession Login(string login, string password)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(login);
        lock (lobby)
            return lobby.Login(login, password);
    }

    internal AuthSession? FindSession(Guid token)
    {
        lock (lobby)
            return lobby.FindSession(token);
    }

    internal void Logout(AuthSession session)
    {
        lock (lobby)
            lobby.Logout(session);
    }

    internal LobbyView Read(AuthSession session)
    {
        lock (lobby)
        {
            var id = session.PlayerId;
            return new LobbyView(lobby.GetPlayer(id), Rules.Select(rule => new RuleView(rule.Id, rule.Name)).ToArray(),
                lobby.GetSelectedRules(id), lobby.GetPlayerPrograms(id).Select(ProgramView.From).ToArray(),
                lobby.IsParticipating(id), lobby.GetPendingProposal(id),
                lobby.GetPlayerBattles(id).Select(Describe).ToArray(), lobby.GetLeaderboard());
        }
    }

    internal ProgramView Upload(AuthSession session, string source)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(source);
        lock (lobby)
            return ProgramView.From(lobby.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, source));
    }

    internal ProgramView SelectAgent(AuthSession session, string agent)
    {
        var typeName = agent switch
        {
            "assault" => "AssaultAgent",
            "patrol" => "PatrolAgent",
            "endurance" => "EnduranceAgent",
            "interceptor" => "InterceptorAgent",
            _ => throw new KeyNotFoundException()
        };
        using var source = typeof(BrowserLobby).Assembly.GetManifestResourceStream($"SpaceBattle.Server.Agents.{typeName}.cs")!;
        using var reader = new StreamReader(source);
        return Upload(session, reader.ReadToEnd());
    }

    internal void Apply(AuthSession session, BrowserRules rules, int programVersionId)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(rules.MovementFuelCost.GetValueOrDefault());
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(rules.MaxFuelTransfer);
        if (!Enum.IsDefined(rules.ShipCollision))
            throw new ArgumentException("shipCollision must be Destroy or Bounce.");

        var id = "rules-" + Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(rules)));
        lock (lobby)
        {
            if (!customRules.Contains(id))
            {
                var movement = JsonSerializer.Serialize(rules.Movement);
                BattleConfig Configure(int first, int second) => Arena(first, second, rules.ShipCollision) with
                {
                    MovementJson = movement,
                    MovementFuelCost = rules.MovementFuelCost,
                    RefuelEnabled = rules.RefuelEnabled,
                    MaxFuelTransfer = rules.MaxFuelTransfer
                };
                _ = new Battle(Configure(1, 2));
                lobby.RegisterRuleSet(new RuleSet(id, "Текстовые правила", Configure, rules.AllowDeclineOnRatingGap));
                customRules.Add(id);
            }

            Apply(session, [id], programVersionId);
        }
    }

    internal void Apply(AuthSession session, string[] ruleSetIds, int programVersionId)
    {
        ArgumentNullException.ThrowIfNull(ruleSetIds);
        lock (lobby)
        {
            if (lobby.IsParticipating(session.PlayerId))
                throw new InvalidOperationException("Participation is already active.");

            lobby.SelectRules(session, ruleSetIds);
            lobby.ActivateParticipation(session, programVersionId);
            Match();
        }
    }

    internal void Cancel(AuthSession session)
    {
        lock (lobby)
        {
            lobby.StopParticipation(session);
            Match();
        }
    }

    internal void Decide(AuthSession session, int proposalId, bool accept)
    {
        lock (lobby)
        {
            if (accept)
                Schedule(lobby.AcceptProposal(session, proposalId, singleMatchPerEntry: true).Battle);
            else
                lobby.DeclineProposal(session, proposalId);

            Match();
        }
    }

    internal BrowserBattle ReadBattle(AuthSession session, int battleId)
    {
        lock (lobby)
            return Describe(FindBattle(session, battleId));
    }

    internal IResult OpenFeed(AuthSession session, int battleId)
    {
        lock (lobby)
        {
            var battle = FindBattle(session, battleId);
            if (battle.State == AssignedBattleState.Assigned)
                return Results.Conflict(new { message = "Battle is waiting to start." });

            return Results.ServerSentEvents(Observe(battleId), "battle");
        }
    }

    internal async IAsyncEnumerable<BattleFrame> Observe(int battleId, [EnumeratorCancellation] CancellationToken token = default)
    {
        var observer = new StreamObserver();
        BattleSubscription subscription;
        BattleFrame initial;
        Task<BattleFinish> run;
        lock (lobby)
        {
            run = matches[battleId];
            subscription = lobby.SubscribeToBattle(battleId, observer);
            initial = new BattleFrame(battleId, subscription.InitialSnapshot, subscription.RecentEvents, true,
                lobby.GetBattle(battleId).State == AssignedBattleState.Completed ? lobby.GetBattleResult(battleId) : null);
        }

        try
        {
            yield return initial;
            if (initial.Result is not null)
                yield break;

            while (true)
            {
                var ready = observer.Updates.Reader.WaitToReadAsync(token).AsTask();
                var next = await Task.WhenAny(ready, run).WaitAsync(token);
                while (observer.Updates.Reader.TryRead(out var update))
                    yield return new BattleFrame(update.BattleId, update.Snapshot, update.NewEvents);

                if (next == run)
                    break;

                if (!await ready)
                    yield break;
            }

            var finish = await run;
            yield return new BattleFrame(battleId, null, [], Result: finish.Result, Error: finish.Error);
        }
        finally
        {
            lock (lobby)
                subscription.Dispose();
        }
    }

    private AssignedBattleInfo FindBattle(AuthSession session, int battleId) =>
        lobby.GetPlayerBattles(session.PlayerId).SingleOrDefault(battle => battle.BattleId == battleId)
        ?? throw new KeyNotFoundException();

    private BrowserBattle Describe(AssignedBattleInfo battle)
    {
        var run = matches[battle.BattleId];
        return new BrowserBattle(battle.BattleId, battle.RuleSetId, battle.State,
            lobby.GetPlayer(battle.Player1Id), lobby.GetPlayer(battle.Player2Id),
            run.IsCompletedSuccessfully ? run.Result.Error : null);
    }

    private void Match()
    {
        MatchmakingOutcome outcome;
        do
        {
            outcome = lobby.RunMatchmaking(singleMatchPerEntry: true);
            Schedule(outcome.Battle);
        }
        while (outcome.Kind != MatchmakingKind.NoMatch);
    }

    private void Schedule(AssignedBattleInfo? battle)
    {
        if (battle is not null)
            matches.Add(battle.BattleId, Run(battle.BattleId));
    }

    private async Task<BattleFinish> Run(int battleId)
    {
        try
        {
            return new BattleFinish(await server.RunMatchedBattleAsync(lobby, battleId, TurnLimit, turnInterval), null);
        }
        catch (Exception error)
        {
            logger.LogError(error, "Could not run browser battle {BattleId}", battleId);
            return new BattleFinish(null, "Сервер прервал выполнение боя.");
        }
    }

    private static BattleConfig Arena(int first, int second, ShipCollisionBehavior collision) => new()
    {
        Width = 24,
        Height = 14,
        TurnLimit = TurnLimit,
        ShipSpeed = 2,
        RocketSpeed = 2,
        MeteoriteSpeed = 1,
        MeteoriteSpawnPeriod = 5,
        MeteoriteSpawns = [new(new(0, 0), 0), new(new(0, 13), 0)],
        ShipCollisionBehavior = collision,
        InitialShips =
        [
            new(10, first, new(3, 5), 0, 30, 8),
            new(11, first, new(3, 8), 0, 30, 8, IsTanker: true),
            new(20, second, new(20, 5), Math.PI, 30, 8),
            new(21, second, new(20, 8), Math.PI, 30, 8, IsTanker: true)
        ]
    };

    internal sealed class StreamObserver : IBattleObserver
    {
        internal Channel<BattleUpdate> Updates { get; } =
            Channel.CreateBounded<BattleUpdate>(new BoundedChannelOptions(32) { SingleReader = true });

        public void OnUpdate(BattleUpdate update)
        {
            if (!Updates.Writer.TryWrite(update))
                Updates.Writer.TryComplete();
        }
    }

    private sealed record BattleFinish(BattleResultRecord? Result, string? Error);
}

internal sealed record RuleView(string Id, string Name);

internal sealed record BrowserRules(
    string[] Movement,
    int? MovementFuelCost = null,
    ShipCollisionBehavior ShipCollision = ShipCollisionBehavior.Destroy,
    bool RefuelEnabled = false,
    int MaxFuelTransfer = 3,
    bool AllowDeclineOnRatingGap = false)
{
    internal static BrowserRules Parse(string text)
    {
        var rules = new BrowserRules([]);
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var line in text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var pair = line.Split('=', 2, StringSplitOptions.TrimEntries);
            if (pair.Length != 2)
                throw new FormatException($"Введите правило в формате «параметр = значение»: {line}");

            var name = pair[0];
            var value = pair[1];
            if (!fields.Add(name))
                throw new FormatException($"Правило «{name}» указано дважды.");

            rules = name switch
            {
                "movement" => rules with { Movement = value.Split(',', StringSplitOptions.TrimEntries) },
                "movementFuelCost" => rules with { MovementFuelCost = ReadNumber(name, value) },
                "shipCollision" => rules with { ShipCollision = Enum.Parse<ShipCollisionBehavior>(value, ignoreCase: true) },
                "refuelEnabled" => rules with { RefuelEnabled = bool.Parse(value) },
                "maxFuelTransfer" => rules with { MaxFuelTransfer = ReadNumber(name, value) },
                "allowDeclineOnRatingGap" => rules with { AllowDeclineOnRatingGap = bool.Parse(value) },
                _ => throw new FormatException($"Неизвестный параметр «{name}».")
            };
        }

        return rules;
    }

    private static int ReadNumber(string name, string value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            ? number : throw new FormatException($"«{name}» должен быть целым числом.");
}

internal sealed record ProgramView(int VersionId, ProgramStatus Status, IReadOnlyList<string> RejectionReasons)
{
    internal static ProgramView From(ProgramVersion version) =>
        new(version.VersionId, version.Status, version.RejectionReasons);
}

internal sealed record BrowserBattle(int BattleId, string RuleSetId, AssignedBattleState State,
    PlayerAccount Player1, PlayerAccount Player2, string? Error);

internal sealed record LobbyView(PlayerAccount Player, RuleView[] Rules, IReadOnlyCollection<string> SelectedRules,
    ProgramView[] Programs, bool Participating, BattleProposal? Proposal, BrowserBattle[] Battles,
    IReadOnlyList<LeaderboardEntry> Leaderboard);

internal sealed record BattleFrame(int BattleId, BattleSnapshot? Snapshot, IReadOnlyList<BattleEvent> Events,
    bool Initial = false, BattleResultRecord? Result = null, string? Error = null);
