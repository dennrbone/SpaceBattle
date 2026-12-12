using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public class EndToEndBattleTests
{
    private const string AliceScriptedAgent = """
        using System.Collections.Generic;
        using System.Linq;
        using SpaceBattle.Core;

        public sealed class AliceAdvanceAndFire : IPlayerProgram
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
            {
                var ship = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                return snapshot.Step < 2
                    ? [BattleOrder.Move(playerId, ship.ShipId)]
                    : [BattleOrder.Fire(playerId, ship.ShipId)];
            }
        }
        """;

    private const string BobScriptedAgent = """
        using System.Collections.Generic;
        using System.Linq;
        using SpaceBattle.Core;

        public sealed class BobRotateInPlace : IPlayerProgram
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
            {
                var ship = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                return [BattleOrder.RotateClockwise(playerId, ship.ShipId)];
            }
        }
        """;

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullLifecycleScriptedBattleReachesPredeterminedOutcome(bool useWorker)
    {
        var server = new SpaceBattleServer();
        server.RegisterRuleSet(new RuleSet(
            "standard-duel",
            "Standard Duel",
            (p1, p2) => new BattleConfig
            {
                Width = 6,
                Height = 6,
                ShipSpeed = 1,
                RocketSpeed = 2,
                MovementFuelCost = 1,
                RocketAmmoCost = 1,
                InitialShips =
                [
                    new ShipSpawn(10, p1, new(1, 2), 0d, Fuel: 3, Rockets: 2),
                    new ShipSpawn(20, p2, new(5, 2), Math.PI, Fuel: 3, Rockets: 1)
                ]
            }));

        var aliceAccount = server.RegisterPlayer("alice", "alice-pass", 1000);
        var bobAccount = server.RegisterPlayer("bob", "bob-pass", 1000);
        var aliceSession = server.Login("alice", "alice-pass");
        var bobSession = server.Login("bob", "bob-pass");

        var aliceVersion = server.UploadProgram(aliceSession, CSharpProgramRuntime.DefaultLanguage, AliceScriptedAgent);
        var bobVersion = server.UploadProgram(bobSession, CSharpProgramRuntime.DefaultLanguage, BobScriptedAgent);
        Assert.Equal(ProgramStatus.Admitted, aliceVersion.Status);
        Assert.Equal(ProgramStatus.Admitted, bobVersion.Status);

        server.SelectRules(aliceSession, ["standard-duel"]);
        server.SelectRules(bobSession, ["standard-duel"]);
        server.ActivateParticipation(aliceSession, aliceVersion.VersionId);
        server.ActivateParticipation(bobSession, bobVersion.VersionId);

        var matchmaking = server.RunMatchmaking();
        Assert.Equal(MatchmakingKind.Assigned, matchmaking.Kind);
        var assigned = matchmaking.Battle!;
        Assert.Equal(("standard-duel", aliceVersion.VersionId, bobVersion.VersionId),
            (assigned.RuleSetId, assigned.Player1VersionId, assigned.Player2VersionId));

        server.StartBattle(assigned.BattleId);
        var observer = new ObservationAndRatingTests.RecordingObserver();
        using var subscription = server.SubscribeToBattle(assigned.BattleId, observer);

        Assert.Equal(0, subscription.InitialSnapshot.Step);
        Assert.Equal(new Vector2D(1, 2), subscription.InitialSnapshot.Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(new Vector2D(5, 2), subscription.InitialSnapshot.Ships.Single(s => s.ShipId == 20).Position);

        using var battleServer = new BattleServer(commandQuantum: 1);
        var result = useWorker
            ? await battleServer.RunMatchedBattleAsync(server, assigned.BattleId).WaitAsync(ServerQueueTests.Timeout)
            : server.RunBattleToCompletion(assigned.BattleId);

        Assert.Equal(assigned.BattleId, result.BattleId);
        Assert.Equal("standard-duel", result.RuleSetId);
        Assert.Equal((aliceAccount.PlayerId, aliceVersion.VersionId, bobAccount.PlayerId, bobVersion.VersionId),
            (result.Player1Id, result.Player1VersionId, result.Player2Id, result.Player2VersionId));
        Assert.Equal(BattleStatus.Won, result.Outcome);
        Assert.Equal(aliceAccount.PlayerId, result.WinnerPlayerId);

        Assert.Equal((3, 6, 0, 1, 1, 1, 0), (
            result.Statistics.Steps,
            result.Statistics.ExecutedOrders,
            result.Statistics.RejectedOrders,
            result.Statistics.RocketsFired,
            result.Statistics.ShipsDisabled,
            result.Statistics.Player1SurvivingShips,
            result.Statistics.Player2SurvivingShips));

        Assert.Equal((1000, 1016, 1000, 984), (
            result.Player1RatingBefore,
            result.Player1RatingAfter,
            result.Player2RatingBefore,
            result.Player2RatingAfter));

        var history = server.GetMatchHistory();
        Assert.Single(history);
        Assert.Equal(result, history[0]);
        Assert.Equal(result, server.GetBattleResult(assigned.BattleId));

        var leaderboard = server.GetLeaderboard();
        Assert.Equal(("alice", 1016, 1, 0, 0),
            (leaderboard[0].Login, leaderboard[0].Rating, leaderboard[0].Wins, leaderboard[0].Losses, leaderboard[0].Draws));
        Assert.Equal(("bob", 984, 0, 1, 0),
            (leaderboard[1].Login, leaderboard[1].Rating, leaderboard[1].Wins, leaderboard[1].Losses, leaderboard[1].Draws));

        Assert.Equal(3, observer.Updates.Count);
        Assert.Equal(new Vector2D(2, 2), observer.Updates[0].Snapshot.Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(new Vector2D(3, 2), observer.Updates[1].Snapshot.Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(BattleStatus.Won, observer.Updates[2].Snapshot.Status);
        Assert.Contains(observer.Updates[2].NewEvents, e => e.Kind == BattleEventKind.WinnerDetermined);
    }
}
