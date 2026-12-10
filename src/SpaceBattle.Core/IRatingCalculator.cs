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
