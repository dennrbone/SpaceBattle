namespace SpaceBattle.Core;

public sealed partial class SpaceBattleServer
{
    public static readonly TimeSpan DefaultSessionLifetime = TimeSpan.FromHours(1);
    public const int DefaultMaxSessionsPerPlayer = 32;

    private readonly IProgramRuntime runtime;
    private readonly BattleScopeParent scopeParent;
    private readonly IRatingCalculator ratingCalculator;
    private readonly IRatingGapPolicy ratingGapPolicy;
    private readonly TimeProvider timeProvider;
    private readonly TimeSpan sessionLifetime;
    private readonly int maxSessionsPerPlayer;
    private readonly object sessionGate = new();
    private readonly Dictionary<int, PlayerRecord> players = new();
    private readonly Dictionary<string, int> playerIdsByLogin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, SessionEntry> sessions = new();
    private readonly Dictionary<int, LinkedList<SessionEntry>> sessionsByPlayer = new();
    private readonly LinkedList<SessionEntry> sessionsByExpiration = new();
    private readonly Dictionary<int, ProgramVersion> programVersions = new();
    private readonly Dictionary<string, RuleSet> ruleSets = new(StringComparer.Ordinal);
    private readonly Dictionary<int, HashSet<string>> selectedRules = new();
    private readonly Dictionary<int, MatchmakingEntry> activeEntries = new();
    private readonly HashSet<(int MinId, int MaxId)> declinedPairs = [];
    private readonly Dictionary<int, ProposalState> proposals = new();
    private readonly Dictionary<int, BattleHost> battles = new();
    private readonly Dictionary<int, BattleResultRecord> results = new();
    private readonly List<BattleResultRecord> history = [];

    private int nextPlayerId = 1;
    private int nextVersionId = 1;
    private int nextProposalId = 1;
    private int nextBattleId = 1;

    public SpaceBattleServer(
        IProgramRuntime? runtime = null,
        IRatingCalculator? ratingCalculator = null,
        IRatingGapPolicy? ratingGapPolicy = null,
        TimeProvider? timeProvider = null,
        TimeSpan? sessionLifetime = null,
        int maxSessionsPerPlayer = DefaultMaxSessionsPerPlayer,
        BattleScopeParent? scopeParent = null)
    {
        var lifetime = sessionLifetime ?? DefaultSessionLifetime;
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(lifetime, TimeSpan.Zero, nameof(sessionLifetime));
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxSessionsPerPlayer);
        this.runtime = runtime ?? new CSharpProgramRuntime();
        this.scopeParent = scopeParent ?? BattleScopeParent.Default;
        this.ratingCalculator = ratingCalculator ?? new EloRatingCalculator();
        this.ratingGapPolicy = ratingGapPolicy ?? new RatioRatingGapPolicy();
        this.timeProvider = timeProvider ?? TimeProvider.System;
        this.sessionLifetime = lifetime;
        this.maxSessionsPerPlayer = maxSessionsPerPlayer;
    }

    public int ActiveSessionCount
    {
        get
        {
            lock (sessionGate)
                return sessions.Count;
        }
    }

    public void RegisterRuleSet(RuleSet ruleSet)
    {
        ArgumentNullException.ThrowIfNull(ruleSet);
        if (string.IsNullOrWhiteSpace(ruleSet.Id))
            throw new ArgumentException("Rule set id cannot be empty.", nameof(ruleSet));

        if (ruleSet.AllowDeclineOnRatingGap && (ruleSet.MaxRatingGapRatio <= 0 || ruleSet.MaxRatingGapRatio > 1))
            throw new ArgumentOutOfRangeException(nameof(ruleSet), "MaxRatingGapRatio must be in (0, 1].");

        ruleSets.Add(ruleSet.Id, ruleSet);
    }

    public PlayerAccount RegisterPlayer(string login, string password, int initialRating = 1000)
    {
        if (string.IsNullOrWhiteSpace(login))
            throw new ArgumentException("Login cannot be empty.", nameof(login));

        if (string.IsNullOrWhiteSpace(password))
            throw new ArgumentException("Password cannot be empty.", nameof(password));

        ArgumentOutOfRangeException.ThrowIfNegative(initialRating);
        if (playerIdsByLogin.ContainsKey(login))
            throw new InvalidOperationException($"Login '{login}' is already registered.");

        var playerId = nextPlayerId++;
        var record = new PlayerRecord(playerId, login, password, initialRating);
        players.Add(playerId, record);
        playerIdsByLogin.Add(login, playerId);
        return record.ToAccount();
    }

    public AuthSession Login(string login, string password)
    {
        if (!playerIdsByLogin.TryGetValue(login, out var playerId) || players[playerId].Password != password)
            throw new UnauthorizedAccessException("Invalid login or password.");

        var playerLogin = players[playerId].Login;
        lock (sessionGate)
        {
            var now = timeProvider.GetUtcNow();
            PruneExpiredSessionsLocked(now);
            if (sessionsByPlayer.TryGetValue(playerId, out var existing))
            {
                while (existing.Count >= maxSessionsPerPlayer)
                    RemoveSessionLocked(existing.First!.Value);
            }

            if (!sessionsByPlayer.TryGetValue(playerId, out var playerSessions))
            {
                playerSessions = new();
                sessionsByPlayer.Add(playerId, playerSessions);
            }

            var expiresAt = now + sessionLifetime;
            var session = new AuthSession(Guid.NewGuid(), playerId, playerLogin, expiresAt);
            var entry = new SessionEntry(session, expiresAt);
            entry.GlobalNode = sessionsByExpiration.AddLast(entry);
            entry.PlayerNode = playerSessions.AddLast(entry);
            sessions.Add(session.Token, entry);
            return session;
        }
    }

    public AuthSession? FindSession(Guid token)
    {
        lock (sessionGate)
        {
            PruneExpiredSessionsLocked(timeProvider.GetUtcNow());
            return sessions.TryGetValue(token, out var entry) ? entry.Session : null;
        }
    }

    public bool RevokeSession(Guid token)
    {
        lock (sessionGate)
        {
            PruneExpiredSessionsLocked(timeProvider.GetUtcNow());
            if (!sessions.TryGetValue(token, out var entry))
                return false;
            RemoveSessionLocked(entry);
            return true;
        }
    }

    public bool RevokeSession(AuthSession session)
    {
        ArgumentNullException.ThrowIfNull(session);
        lock (sessionGate)
        {
            PruneExpiredSessionsLocked(timeProvider.GetUtcNow());
            if (!sessions.TryGetValue(session.Token, out var entry) || entry.Session.PlayerId != session.PlayerId)
                return false;
            RemoveSessionLocked(entry);
            return true;
        }
    }

    public int PruneExpiredSessions()
    {
        lock (sessionGate)
            return PruneExpiredSessionsLocked(timeProvider.GetUtcNow());
    }

    public PlayerAccount GetPlayer(int playerId) => players[playerId].ToAccount();

    public ProgramVersion UploadProgram(AuthSession session, string language, string sourceCode)
    {
        var playerId = RequirePlayerId(session);
        var reasons = ValidateProgram(language, sourceCode);
        var status = reasons.Count == 0 ? ProgramStatus.Admitted : ProgramStatus.Rejected;
        var version = new ProgramVersion(nextVersionId++, playerId, language, sourceCode, status, reasons);
        programVersions.Add(version.VersionId, version);
        return version;
    }

    public ProgramVersion GetProgramVersion(int versionId) => programVersions[versionId];

    public IReadOnlyList<ProgramVersion> GetPlayerPrograms(int playerId) =>
        programVersions.Values.Where(version => version.PlayerId == playerId).OrderBy(version => version.VersionId).ToArray();

    public void SelectRules(AuthSession session, IReadOnlyCollection<string> ruleSetIds)
    {
        var playerId = RequirePlayerId(session);
        if (ruleSetIds.Count == 0 || ruleSetIds.Any(id => !ruleSets.ContainsKey(id)))
            throw new ArgumentException("At least one registered rule set must be selected.", nameof(ruleSetIds));

        selectedRules[playerId] = new HashSet<string>(ruleSetIds, StringComparer.Ordinal);
    }

    public void ActivateParticipation(AuthSession session, int? programVersionId = null)
    {
        var playerId = RequirePlayerId(session);
        if (!selectedRules.TryGetValue(playerId, out var allowedRules))
            throw new InvalidOperationException("Player must select allowed rules before activating participation.");

        var version = ResolveAdmittedVersion(playerId, programVersionId);
        ClearDeclinedPairs(playerId);
        activeEntries[playerId] = new MatchmakingEntry(
            playerId,
            version.VersionId,
            allowedRules.OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    public void StopParticipation(AuthSession session)
    {
        var playerId = RequirePlayerId(session);
        activeEntries.Remove(playerId);
        ClearDeclinedPairs(playerId);
        foreach (var proposal in proposals.Values.Where(p => p.Status == ProposalStatus.Pending && p.Involves(playerId)))
            proposal.Status = ProposalStatus.Cancelled;
    }

    public MatchmakingOutcome RunMatchmaking()
    {
        var busyPlayers = proposals.Values
            .Where(proposal => proposal.Status == ProposalStatus.Pending)
            .SelectMany(proposal => new[] { proposal.Player1Id, proposal.Player2Id })
            .ToHashSet();

        var candidates = activeEntries.Values
            .Where(entry => !busyPlayers.Contains(entry.PlayerId))
            .OrderBy(entry => entry.PlayerId)
            .ToArray();

        MatchCandidate? best = null;
        for (var i = 0; i < candidates.Length; i++)
        {
            for (var j = i + 1; j < candidates.Length; j++)
            {
                var first = candidates[i];
                var second = candidates[j];
                var commonRuleId = first.AllowedRuleSetIds.FirstOrDefault(id => second.AllowedRuleSetIds.Contains(id));
                if (commonRuleId is null)
                    continue;

                var candidate = new MatchCandidate(
                    first,
                    second,
                    ruleSets[commonRuleId],
                    declinedPairs.Contains(PairKey(first.PlayerId, second.PlayerId)),
                    CountPreviousMatches(first.PlayerId, second.PlayerId),
                    Math.Abs(players[first.PlayerId].Rating - players[second.PlayerId].Rating));

                if (best is null || candidate.IsBetterThan(best))
                    best = candidate;
            }
        }

        if (best is null)
            return new MatchmakingOutcome(MatchmakingKind.NoMatch, null, null);

        if (ratingGapPolicy.RequiresProposal(best.RuleSet, players[best.First.PlayerId].Rating, players[best.Second.PlayerId].Rating))
        {
            var proposal = new ProposalState(
                nextProposalId++,
                best.RuleSet,
                best.First.PlayerId,
                best.First.ProgramVersionId,
                best.Second.PlayerId,
                best.Second.ProgramVersionId);
            proposals.Add(proposal.ProposalId, proposal);
            return new MatchmakingOutcome(MatchmakingKind.Proposed, proposal.ToModel(), null);
        }

        var assigned = AssignBattle(
            best.RuleSet,
            best.First.PlayerId,
            best.First.ProgramVersionId,
            best.Second.PlayerId,
            best.Second.ProgramVersionId);
        return new MatchmakingOutcome(MatchmakingKind.Assigned, null, assigned.ToInfo());
    }

    public ProposalDecision AcceptProposal(AuthSession session, int proposalId)
    {
        var playerId = RequirePlayerId(session);
        var proposal = proposals[proposalId];
        if (proposal.Status != ProposalStatus.Pending || !proposal.Involves(playerId))
            throw new InvalidOperationException("Proposal is not pending for this player.");

        if (playerId == proposal.Player1Id)
            proposal.Player1Accepted = true;
        else
            proposal.Player2Accepted = true;

        if (!proposal.Player1Accepted || !proposal.Player2Accepted)
            return new ProposalDecision(proposal.ToModel(), null);

        proposal.Status = ProposalStatus.Accepted;
        var assigned = AssignBattle(
            proposal.RuleSet,
            proposal.Player1Id,
            proposal.Player1VersionId,
            proposal.Player2Id,
            proposal.Player2VersionId);
        return new ProposalDecision(proposal.ToModel(), assigned.ToInfo());
    }

    public BattleProposal DeclineProposal(AuthSession session, int proposalId)
    {
        var playerId = RequirePlayerId(session);
        var proposal = proposals[proposalId];
        if (proposal.Status != ProposalStatus.Pending || !proposal.Involves(playerId))
            throw new InvalidOperationException("Proposal is not pending for this player.");

        proposal.Status = ProposalStatus.Declined;
        declinedPairs.Add(PairKey(proposal.Player1Id, proposal.Player2Id));
        return proposal.ToModel();
    }

    public BattleProposal GetProposal(int proposalId) => proposals[proposalId].ToModel();

    public AssignedBattleInfo GetBattle(int battleId) => battles[battleId].ToInfo();

    public IReadOnlyList<AssignedBattleInfo> GetPlayerBattles(int playerId) =>
        battles.Values
            .Where(battle => battle.Player1Id == playerId || battle.Player2Id == playerId)
            .OrderBy(battle => battle.BattleId)
            .Select(battle => battle.ToInfo())
            .ToArray();

    public BattleSnapshot StartBattle(int battleId)
    {
        var host = battles[battleId];
        if (host.State != AssignedBattleState.Assigned)
            throw new InvalidOperationException("Battle has already been started.");

        var player1Launch = runtime.Launch(host.Player1Version.Language, host.Player1Version.SourceCode);
        if (!player1Launch.Succeeded)
            throw new InvalidOperationException($"Failed to start player 1 program: {string.Join("; ", player1Launch.Errors)}");

        var player2Launch = runtime.Launch(host.Player2Version.Language, host.Player2Version.SourceCode);
        if (!player2Launch.Succeeded)
        {
            player1Launch.Session!.Dispose();
            throw new InvalidOperationException($"Failed to start player 2 program: {string.Join("; ", player2Launch.Errors)}");
        }

        var battle = new Battle(scopeParent, host.PinnedConfig);
        host.Start(battle, player1Launch.Session!, player2Launch.Session!);
        return battle.GetSnapshot();
    }

    public BattleSubscription SubscribeToBattle(int battleId, IBattleObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var host = battles[battleId];
        if (host.Battle is null)
            throw new InvalidOperationException("Battle must be started before observing.");

        host.Observers.Add(observer);
        return new BattleSubscription(battleId, host.Battle.GetSnapshot(), () => host.Observers.Remove(observer));
    }

    public BattleStepResult ExecuteBattleTurn(int battleId)
    {
        var host = battles[battleId];
        if (host.State != AssignedBattleState.Running)
            throw new InvalidOperationException("Battle is not currently running.");

        var battle = host.Battle!;
        var eventCursor = battle.Events.Count;
        var snapshot = battle.GetSnapshot();

        SubmitProgramOrders(host, battle, host.Player1Id, host.Player1Session!, snapshot);
        SubmitProgramOrders(host, battle, host.Player2Id, host.Player2Session!, snapshot);

        while (battle.ProcessNextCommand() is { } outcome)
        {
            if (outcome.Succeeded)
                host.ExecutedOrders++;
            else
                host.RejectedOrders++;
        }

        var stepResult = battle.AdvanceStep();
        NotifyObservers(host, eventCursor);

        if (battle.Status != BattleStatus.InProgress)
            CompleteBattle(battleId);

        return stepResult;
    }

    public BattleResultRecord RunBattleToCompletion(int battleId, int maxTurns = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTurns);
        var host = battles[battleId];
        for (var turn = 0; turn < maxTurns && host.State == AssignedBattleState.Running; turn++)
            ExecuteBattleTurn(battleId);

        return CompleteBattle(battleId);
    }

    public BattleResultRecord CompleteBattle(int battleId)
    {
        if (results.TryGetValue(battleId, out var existing))
            return existing;

        var host = battles[battleId];
        if (host.Battle is null || host.Battle.Status == BattleStatus.InProgress)
            throw new InvalidOperationException("Battle has not finished yet.");

        var battle = host.Battle;
        var snapshot = battle.GetSnapshot();
        var stats = new BattleStatistics(
            snapshot.Step,
            host.ExecutedOrders,
            host.RejectedOrders,
            battle.Events.Count(e => e.Kind == BattleEventKind.RocketFired),
            battle.Events.Count(e => e.Kind == BattleEventKind.ShipDisabled),
            snapshot.Ships.Count(s => s.PlayerId == host.Player1Id && s.IsActive),
            snapshot.Ships.Count(s => s.PlayerId == host.Player2Id && s.IsActive));

        var player1 = players[host.Player1Id];
        var player2 = players[host.Player2Id];
        var rating1Before = player1.Rating;
        var rating2Before = player2.Rating;

        var (rating1After, rating2After) = ratingCalculator.Calculate(
            rating1Before,
            rating2Before,
            battle.Status,
            battle.WinnerPlayerId,
            host.Player1Id);

        player1.Rating = rating1After;
        player2.Rating = rating2After;

        if (battle.Status == BattleStatus.Draw)
        {
            player1.Draws++;
            player2.Draws++;
        }
        else if (battle.WinnerPlayerId == host.Player1Id)
        {
            player1.Wins++;
            player2.Losses++;
        }
        else
        {
            player2.Wins++;
            player1.Losses++;
        }

        var record = new BattleResultRecord(
            battleId,
            host.RuleSetId,
            host.Player1Id,
            host.Player1Version.VersionId,
            host.Player2Id,
            host.Player2Version.VersionId,
            battle.Status,
            battle.WinnerPlayerId,
            stats,
            rating1Before,
            player1.Rating,
            rating2Before,
            player2.Rating);

        results.Add(battleId, record);
        history.Add(record);
        host.Finish();
        return record;
    }

    public BattleResultRecord GetBattleResult(int battleId) => results[battleId];

    public IReadOnlyList<BattleResultRecord> GetMatchHistory() => history.ToArray();

    public IReadOnlyList<LeaderboardEntry> GetLeaderboard() =>
        players.Values
            .OrderByDescending(player => player.Rating)
            .ThenByDescending(player => player.Wins)
            .ThenBy(player => player.PlayerId)
            .Select(player => new LeaderboardEntry(player.PlayerId, player.Login, player.Rating, player.Wins, player.Losses, player.Draws))
            .ToArray();

    internal int CountPreviousMatches(int firstPlayerId, int secondPlayerId)
    {
        var (min, max) = PairKey(firstPlayerId, secondPlayerId);
        return history.Count(record =>
            Math.Min(record.Player1Id, record.Player2Id) == min
            && Math.Max(record.Player1Id, record.Player2Id) == max);
    }

    private static (int MinId, int MaxId) PairKey(int firstPlayerId, int secondPlayerId) =>
        (Math.Min(firstPlayerId, secondPlayerId), Math.Max(firstPlayerId, secondPlayerId));

    private void ClearDeclinedPairs(int playerId) =>
        declinedPairs.RemoveWhere(pair => pair.MinId == playerId || pair.MaxId == playerId);

    private int RequirePlayerId(AuthSession session)
    {
        if (FindSession(session.Token) is not { } stored || stored.PlayerId != session.PlayerId)
            throw new UnauthorizedAccessException("Session is not authenticated.");

        return stored.PlayerId;
    }

    private int PruneExpiredSessionsLocked(DateTimeOffset now)
    {
        var removed = 0;
        while (sessionsByExpiration.First is { } oldest && oldest.Value.ExpiresAt <= now)
        {
            RemoveSessionLocked(oldest.Value);
            removed++;
        }
        return removed;
    }

    private void RemoveSessionLocked(SessionEntry entry)
    {
        sessions.Remove(entry.Session.Token);
        sessionsByExpiration.Remove(entry.GlobalNode!);
        var playerId = entry.Session.PlayerId;
        var playerSessions = sessionsByPlayer[playerId];
        playerSessions.Remove(entry.PlayerNode!);
        if (playerSessions.Count == 0)
            sessionsByPlayer.Remove(playerId);
    }

    private IReadOnlyList<string> ValidateProgram(string language, string sourceCode)
    {
        var launch = runtime.Launch(language, sourceCode);
        if (!launch.Succeeded)
            return launch.Errors;

        using var session = launch.Session!;
        var probeSnapshot = CreateProbeSnapshot();
        IReadOnlyList<BattleOrder> probeOrders;
        try
        {
            probeOrders = session.DecideOrders(1, probeSnapshot);
        }
        catch (Exception error)
        {
            return [$"Program threw during contract check: {error.Message}"];
        }

        if (probeOrders is null)
            return ["Program returned null instead of an order list."];

        foreach (var order in probeOrders)
        {
            if (order.PlayerId != 1 || order.ShipId != 10)
                return ["Program issued an order outside its own ship contract."];
        }

        return [];
    }

    private static BattleSnapshot CreateProbeSnapshot() => new(
        6,
        6,
        0,
        BattleStatus.InProgress,
        null,
        [
            new ShipSnapshot(10, 1, new(1, 1), 0d, new(1, 0), 3, 2, false, true),
            new ShipSnapshot(20, 2, new(4, 4), Math.PI, new(-1, 0), 3, 2, false, true)
        ],
        [],
        []);

    private ProgramVersion ResolveAdmittedVersion(int playerId, int? requestedVersionId)
    {
        if (requestedVersionId is int versionId)
        {
            if (!programVersions.TryGetValue(versionId, out var version)
                || version.PlayerId != playerId
                || version.Status != ProgramStatus.Admitted)
                throw new InvalidOperationException("Requested program version is not an admitted version owned by the player.");

            return version;
        }

        return programVersions.Values
            .Where(version => version.PlayerId == playerId && version.Status == ProgramStatus.Admitted)
            .OrderByDescending(version => version.VersionId)
            .FirstOrDefault()
            ?? throw new InvalidOperationException("Player has no admitted program version.");
    }

    private BattleHost AssignBattle(
        RuleSet ruleSet,
        int player1Id,
        int player1VersionId,
        int player2Id,
        int player2VersionId)
    {
        var battleId = nextBattleId++;
        var pinnedConfig = ruleSet.CreateBattleConfig(player1Id, player2Id);
        var host = new BattleHost(
            battleId,
            ruleSet.Id,
            pinnedConfig,
            player1Id,
            programVersions[player1VersionId],
            player2Id,
            programVersions[player2VersionId]);
        battles.Add(battleId, host);
        return host;
    }

    private static void SubmitProgramOrders(
        BattleHost host,
        Battle battle,
        int playerId,
        IPlayerProgramSession session,
        BattleSnapshot snapshot)
    {
        IReadOnlyList<BattleOrder>? decided;
        try
        {
            decided = session.DecideOrders(playerId, snapshot);
        }
        catch
        {
            host.RejectedOrders++;
            return;
        }

        if (decided is null)
        {
            host.RejectedOrders++;
            return;
        }

        foreach (var order in decided)
        {
            if (order.PlayerId != playerId || !battle.Accepts(order))
                host.RejectedOrders++;
            else
                battle.Submit(order);
        }
    }

    private static void NotifyObservers(BattleHost host, int previousEventCount)
    {
        if (host.Observers.Count == 0)
            return;

        var battle = host.Battle!;
        var newEvents = battle.Events.Skip(previousEventCount).ToArray();
        var update = new BattleUpdate(host.BattleId, battle.GetSnapshot(), newEvents);
        foreach (var observer in host.Observers.ToArray())
            observer.OnUpdate(update);
    }

    private sealed class SessionEntry(AuthSession session, DateTimeOffset expiresAt)
    {
        public AuthSession Session { get; } = session;
        public DateTimeOffset ExpiresAt { get; } = expiresAt;
        public LinkedListNode<SessionEntry>? GlobalNode { get; set; }
        public LinkedListNode<SessionEntry>? PlayerNode { get; set; }
    }

    private sealed class PlayerRecord(int playerId, string login, string password, int rating)
    {
        public int PlayerId { get; } = playerId;
        public string Login { get; } = login;
        public string Password { get; } = password;
        public int Rating { get; set; } = rating;
        public int Wins { get; set; }
        public int Losses { get; set; }
        public int Draws { get; set; }

        public PlayerAccount ToAccount() => new(PlayerId, Login, Rating);
    }

    private sealed record MatchmakingEntry(int PlayerId, int ProgramVersionId, string[] AllowedRuleSetIds);

    private sealed record MatchCandidate(
        MatchmakingEntry First,
        MatchmakingEntry Second,
        RuleSet RuleSet,
        bool PreviouslyDeclined,
        int PreviousMatches,
        int RatingDiff)
    {
        public bool IsBetterThan(MatchCandidate other) =>
            PreviouslyDeclined != other.PreviouslyDeclined
                ? !PreviouslyDeclined
                : PreviousMatches != other.PreviousMatches
                    ? PreviousMatches < other.PreviousMatches
                    : RatingDiff < other.RatingDiff;
    }

    private sealed class ProposalState(
        int proposalId,
        RuleSet ruleSet,
        int player1Id,
        int player1VersionId,
        int player2Id,
        int player2VersionId)
    {
        public int ProposalId { get; } = proposalId;
        public RuleSet RuleSet { get; } = ruleSet;
        public int Player1Id { get; } = player1Id;
        public int Player1VersionId { get; } = player1VersionId;
        public int Player2Id { get; } = player2Id;
        public int Player2VersionId { get; } = player2VersionId;
        public ProposalStatus Status { get; set; } = ProposalStatus.Pending;
        public bool Player1Accepted { get; set; }
        public bool Player2Accepted { get; set; }

        public bool Involves(int playerId) => playerId == Player1Id || playerId == Player2Id;

        public BattleProposal ToModel() => new(
            ProposalId,
            RuleSet.Id,
            Player1Id,
            Player1VersionId,
            Player2Id,
            Player2VersionId,
            Status,
            Player1Accepted,
            Player2Accepted);
    }

    private sealed class BattleHost(
        int battleId,
        string ruleSetId,
        BattleConfig pinnedConfig,
        int player1Id,
        ProgramVersion player1Version,
        int player2Id,
        ProgramVersion player2Version)
    {
        public int BattleId { get; } = battleId;
        public string RuleSetId { get; } = ruleSetId;
        public BattleConfig PinnedConfig { get; } = pinnedConfig;
        public int Player1Id { get; } = player1Id;
        public ProgramVersion Player1Version { get; } = player1Version;
        public int Player2Id { get; } = player2Id;
        public ProgramVersion Player2Version { get; } = player2Version;
        public AssignedBattleState State { get; private set; } = AssignedBattleState.Assigned;
        public Battle? Battle { get; private set; }
        public IPlayerProgramSession? Player1Session { get; private set; }
        public IPlayerProgramSession? Player2Session { get; private set; }
        public List<IBattleObserver> Observers { get; } = [];
        public int ExecutedOrders { get; set; }
        public int RejectedOrders { get; set; }

        public void Start(Battle battle, IPlayerProgramSession player1Session, IPlayerProgramSession player2Session)
        {
            Battle = battle;
            Player1Session = player1Session;
            Player2Session = player2Session;
            State = AssignedBattleState.Running;
        }

        public void Finish()
        {
            Player1Session!.Dispose();
            Player2Session!.Dispose();
            State = AssignedBattleState.Completed;
        }

        public AssignedBattleInfo ToInfo() => new(
            BattleId,
            RuleSetId,
            Player1Id,
            Player1Version.VersionId,
            Player2Id,
            Player2Version.VersionId,
            State);
    }
}
