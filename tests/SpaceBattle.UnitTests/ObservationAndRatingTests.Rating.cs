using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class ObservationAndRatingTests
{
    [Fact]
    public void UpdatesRatingsHistoryAndLeaderboardIdempotentlyAndUsesHistoryInMatchmaking()
    {
        var server = new SpaceBattleServer();
        server.RegisterRuleSet(MatchmakingAndServerTests.CreateDuelRule("duel"));

        var alice = server.Login(server.RegisterPlayer("alice", "pw", 1000).Login, "pw");
        var bob = server.Login(server.RegisterPlayer("bob", "pw", 1000).Login, "pw");
        var charlie = server.Login(server.RegisterPlayer("charlie", "pw", 1040).Login, "pw");

        var aliceRotate = server.UploadProgram(alice, CSharpProgramRuntime.DefaultLanguage, MatchmakingAndServerTests.ValidRotateProgram);
        var bobFire = server.UploadProgram(bob, CSharpProgramRuntime.DefaultLanguage, DoubleFireProgram);
        var charlieFire = server.UploadProgram(charlie, CSharpProgramRuntime.DefaultLanguage, MatchmakingAndServerTests.ValidFireProgram);

        server.SelectRules(alice, ["duel"]);
        server.SelectRules(bob, ["duel"]);
        server.ActivateParticipation(alice, aliceRotate.VersionId);
        server.ActivateParticipation(bob, bobFire.VersionId);

        var battle1 = server.RunMatchmaking().Battle!;
        server.StartBattle(battle1.BattleId);
        var result1 = server.RunBattleToCompletion(battle1.BattleId);

        Assert.Equal((BattleStatus.Won, bob.PlayerId), (result1.Outcome, result1.WinnerPlayerId));
        Assert.Equal((1000, 984, 1000, 1016),
            (result1.Player1RatingBefore, result1.Player1RatingAfter, result1.Player2RatingBefore, result1.Player2RatingAfter));
        Assert.Equal(1, result1.Statistics.RejectedOrders);
        Assert.Equal((2, 0, 1), (result1.Statistics.RocketsFired, result1.Statistics.Player1SurvivingShips, result1.Statistics.Player2SurvivingShips));

        var repeatedComplete = server.CompleteBattle(battle1.BattleId);
        var fetched = server.GetBattleResult(battle1.BattleId);
        Assert.Equal(result1, repeatedComplete);
        Assert.Equal(result1, fetched);
        Assert.Single(server.GetMatchHistory());
        Assert.Equal(1, server.CountPreviousMatches(alice.PlayerId, bob.PlayerId));
        Assert.Equal(1, server.CountPreviousMatches(bob.PlayerId, alice.PlayerId));
        Assert.Equal(984, server.GetPlayer(alice.PlayerId).Rating);
        Assert.Equal(1016, server.GetPlayer(bob.PlayerId).Rating);

        server.SelectRules(charlie, ["duel"]);
        server.ActivateParticipation(charlie, charlieFire.VersionId);

        var nextMatch = server.RunMatchmaking();
        Assert.Equal(MatchmakingKind.Assigned, nextMatch.Kind);
        Assert.Equal((bob.PlayerId, charlie.PlayerId), (nextMatch.Battle!.Player1Id, nextMatch.Battle.Player2Id));

        server.StartBattle(nextMatch.Battle.BattleId);
        var drawResult = server.RunBattleToCompletion(nextMatch.Battle.BattleId);
        Assert.Equal((BattleStatus.Draw, (int?)null), (drawResult.Outcome, drawResult.WinnerPlayerId));
        Assert.Equal((0, 0), (drawResult.Statistics.Player1SurvivingShips, drawResult.Statistics.Player2SurvivingShips));
        Assert.True(drawResult.Player1RatingAfter > drawResult.Player1RatingBefore);
        Assert.True(drawResult.Player2RatingAfter < drawResult.Player2RatingBefore);

        var leaderboard = server.GetLeaderboard();
        Assert.Equal(3, leaderboard.Count);
        Assert.Equal(charlie.PlayerId, leaderboard[0].PlayerId);
        Assert.Equal((0, 0, 1), (leaderboard[0].Wins, leaderboard[0].Losses, leaderboard[0].Draws));
        Assert.Equal(bob.PlayerId, leaderboard[1].PlayerId);
        Assert.Equal((1, 0, 1), (leaderboard[1].Wins, leaderboard[1].Losses, leaderboard[1].Draws));
        Assert.Equal(alice.PlayerId, leaderboard[2].PlayerId);
        Assert.Equal((0, 1, 0), (leaderboard[2].Wins, leaderboard[2].Losses, leaderboard[2].Draws));

        server.StopParticipation(bob);
        var rematch = server.RunMatchmaking();
        Assert.Equal((alice.PlayerId, charlie.PlayerId), (rematch.Battle!.Player1Id, rematch.Battle.Player2Id));
    }

    [Fact]
    public void SupportsReplacingRatingCalculatorAndGapPolicyWithoutModifyingServer()
    {
        var server = new SpaceBattleServer(
            ratingCalculator: new FixedDeltaRatingCalculator(100),
            ratingGapPolicy: new AlwaysProposeGapPolicy());
        server.RegisterRuleSet(MatchmakingAndServerTests.CreateDuelRule("duel"));

        var p1 = server.Login(server.RegisterPlayer("p1", "pw", 1000).Login, "pw");
        var p2 = server.Login(server.RegisterPlayer("p2", "pw", 1000).Login, "pw");
        server.UploadProgram(p1, CSharpProgramRuntime.DefaultLanguage, MatchmakingAndServerTests.ValidFireProgram);
        server.UploadProgram(p2, CSharpProgramRuntime.DefaultLanguage, MatchmakingAndServerTests.ValidRotateProgram);
        server.SelectRules(p1, ["duel"]);
        server.SelectRules(p2, ["duel"]);
        server.ActivateParticipation(p1);
        server.ActivateParticipation(p2);

        var proposal = server.RunMatchmaking().Proposal!;
        server.AcceptProposal(p1, proposal.ProposalId);
        var battle = server.AcceptProposal(p2, proposal.ProposalId).Battle!;

        server.StartBattle(battle.BattleId);
        var result = server.RunBattleToCompletion(battle.BattleId);

        Assert.Equal((1100, 900), (result.Player1RatingAfter, result.Player2RatingAfter));
        Assert.Equal((1100, 900), (server.GetPlayer(p1.PlayerId).Rating, server.GetPlayer(p2.PlayerId).Rating));
    }

    private sealed class FixedDeltaRatingCalculator(int delta) : IRatingCalculator
    {
        public (int Player1Rating, int Player2Rating) Calculate(
            int player1Rating,
            int player2Rating,
            BattleStatus outcome,
            int? winnerPlayerId,
            int player1Id) =>
            (player1Rating + delta, player2Rating - delta);
    }

    private sealed class AlwaysProposeGapPolicy : IRatingGapPolicy
    {
        public bool RequiresProposal(RuleSet ruleSet, int firstRating, int secondRating) => true;
    }
}
