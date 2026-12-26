namespace SpaceBattle.Core;

public sealed partial class SpaceBattleServer
{
    private readonly IProgramRuntime runtime;
    private readonly IRatingCalculator ratingCalculator;
    private readonly IRatingGapPolicy ratingGapPolicy;
    private readonly Dictionary<int, PlayerRecord> players = new();
    private readonly Dictionary<string, int> playerIdsByLogin = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, AuthSession> sessions = new();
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
        IRatingGapPolicy? ratingGapPolicy = null)
    {
        this.runtime = runtime ?? new CSharpProgramRuntime();
        this.ratingCalculator = ratingCalculator ?? new EloRatingCalculator();
        this.ratingGapPolicy = ratingGapPolicy ?? new RatioRatingGapPolicy();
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

        var session = new AuthSession(Guid.NewGuid(), playerId, players[playerId].Login);
        sessions.Add(session.Token, session);
        return session;
    }

    public PlayerAccount GetPlayer(int playerId) => players[playerId].ToAccount();

    public AuthSession? FindSession(Guid token) => sessions.GetValueOrDefault(token);

    public void Logout(AuthSession session)
    {
        RequirePlayerId(session);
        sessions.Remove(session.Token);
    }

    private int RequirePlayerId(AuthSession session)
    {
        if (!sessions.TryGetValue(session.Token, out var stored) || stored.PlayerId != session.PlayerId)
            throw new UnauthorizedAccessException("Session is not authenticated.");

        return stored.PlayerId;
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
}
