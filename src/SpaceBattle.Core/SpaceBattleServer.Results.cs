namespace SpaceBattle.Core;

public sealed partial class SpaceBattleServer
{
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
}
