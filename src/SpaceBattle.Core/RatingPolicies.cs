namespace SpaceBattle.Core;

public interface IRatingCalculator
{
    (int Player1Rating, int Player2Rating) Calculate(
        int player1Rating,
        int player2Rating,
        BattleStatus outcome,
        int? winnerPlayerId,
        int player1Id);
}

public sealed class EloRatingCalculator(int kFactor = 32) : IRatingCalculator
{
    public (int Player1Rating, int Player2Rating) Calculate(
        int player1Rating,
        int player2Rating,
        BattleStatus outcome,
        int? winnerPlayerId,
        int player1Id)
    {
        var score1 = outcome == BattleStatus.Draw
            ? 0.5
            : winnerPlayerId == player1Id ? 1.0 : 0.0;
        var expected1 = 1.0 / (1.0 + Math.Pow(10.0, (player2Rating - player1Rating) / 400.0));
        var delta1 = (int)Math.Round(kFactor * (score1 - expected1));
        return (Math.Max(0, player1Rating + delta1), Math.Max(0, player2Rating - delta1));
    }
}

public interface IRatingGapPolicy
{
    bool RequiresProposal(RuleSet ruleSet, int firstRating, int secondRating);
}

public sealed class RatioRatingGapPolicy : IRatingGapPolicy
{
    public bool RequiresProposal(RuleSet ruleSet, int firstRating, int secondRating)
    {
        if (!ruleSet.AllowDeclineOnRatingGap)
            return false;

        var higher = Math.Max(firstRating, secondRating);
        if (higher == 0)
            return false;

        var lower = Math.Min(firstRating, secondRating);
        return (higher - lower) / (double)higher >= ruleSet.MaxRatingGapRatio;
    }
}
