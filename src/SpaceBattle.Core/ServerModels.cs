namespace SpaceBattle.Core;

public sealed record PlayerAccount(int PlayerId, string Login, int Rating);

public sealed record AuthSession(Guid Token, int PlayerId, string Login);

public enum ProgramStatus
{
    Admitted,
    Rejected
}

public sealed record ProgramVersion(
    int VersionId,
    int PlayerId,
    string Language,
    string SourceCode,
    ProgramStatus Status,
    IReadOnlyList<string> RejectionReasons);

public sealed record RuleSet(
    string Id,
    string Name,
    Func<int, int, BattleConfig> CreateBattleConfig,
    bool AllowDeclineOnRatingGap = false,
    double MaxRatingGapRatio = 0.5);

public enum ProposalStatus
{
    Pending,
    Accepted,
    Declined,
    Cancelled
}

public sealed record BattleProposal(
    int ProposalId,
    string RuleSetId,
    int Player1Id,
    int Player1VersionId,
    int Player2Id,
    int Player2VersionId,
    ProposalStatus Status,
    bool Player1Accepted,
    bool Player2Accepted);

public enum MatchmakingKind
{
    NoMatch,
    Proposed,
    Assigned
}

public sealed record MatchmakingOutcome(
    MatchmakingKind Kind,
    BattleProposal? Proposal,
    AssignedBattleInfo? Battle);

public sealed record ProposalDecision(
    BattleProposal Proposal,
    AssignedBattleInfo? Battle);

public enum AssignedBattleState
{
    Assigned,
    Running,
    Completed
}

public sealed record AssignedBattleInfo(
    int BattleId,
    string RuleSetId,
    int Player1Id,
    int Player1VersionId,
    int Player2Id,
    int Player2VersionId,
    AssignedBattleState State);

public sealed record BattleStatistics(
    int Steps,
    int ExecutedOrders,
    int RejectedOrders,
    int RocketsFired,
    int ShipsDisabled,
    int Player1SurvivingShips,
    int Player2SurvivingShips);

public sealed record BattleResultRecord(
    int BattleId,
    string RuleSetId,
    int Player1Id,
    int Player1VersionId,
    int Player2Id,
    int Player2VersionId,
    BattleStatus Outcome,
    int? WinnerPlayerId,
    BattleStatistics Statistics,
    int Player1RatingBefore,
    int Player1RatingAfter,
    int Player2RatingBefore,
    int Player2RatingAfter);

public sealed record LeaderboardEntry(
    int PlayerId,
    string Login,
    int Rating,
    int Wins,
    int Losses,
    int Draws);

public sealed record BattleUpdate(
    int BattleId,
    BattleSnapshot Snapshot,
    IReadOnlyList<BattleEvent> NewEvents);

public sealed class BattleSubscription : IDisposable
{
    private Action? unsubscribe;

    internal BattleSubscription(int battleId, BattleSnapshot initialSnapshot, IReadOnlyList<BattleEvent> recentEvents,
        Action unsubscribe)
    {
        BattleId = battleId;
        InitialSnapshot = initialSnapshot;
        RecentEvents = recentEvents;
        this.unsubscribe = unsubscribe;
    }

    public int BattleId { get; }
    public BattleSnapshot InitialSnapshot { get; }
    public IReadOnlyList<BattleEvent> RecentEvents { get; }

    public void Dispose()
    {
        var action = unsubscribe;
        if (action is null)
            return;

        unsubscribe = null;
        action();
    }
}
