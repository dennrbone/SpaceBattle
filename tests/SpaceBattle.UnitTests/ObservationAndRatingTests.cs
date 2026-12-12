using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class ObservationAndRatingTests
{
    private const string DoubleFireProgram = """
        using System.Collections.Generic;
        using System.Linq;
        using SpaceBattle.Core;

        public sealed class DoubleFireAgent : IPlayerProgram
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
            {
                var ownShip = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                return
                [
                    BattleOrder.Fire(playerId, ownShip.ShipId),
                    BattleOrder.Fire(playerId, ownShip.ShipId),
                    BattleOrder.Fire(playerId, ownShip.ShipId)
                ];
            }
        }
        """;

    [Fact]
    public void ObserverReceivesSnapshotAndIsolatedUpdatesUntilUnsubscribe()
    {
        var server = new SpaceBattleServer();
        server.RegisterRuleSet(MatchmakingAndServerTests.CreateDuelRule("duel"));

        var p1 = server.Login(server.RegisterPlayer("p1", "pw", 1000).Login, "pw");
        var p2 = server.Login(server.RegisterPlayer("p2", "pw", 1000).Login, "pw");
        var p3 = server.Login(server.RegisterPlayer("p3", "pw", 1000).Login, "pw");
        var p4 = server.Login(server.RegisterPlayer("p4", "pw", 1000).Login, "pw");

        foreach (var session in new[] { p1, p2, p3, p4 })
        {
            server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, MatchmakingAndServerTests.ValidRotateProgram);
            server.SelectRules(session, ["duel"]);
            server.ActivateParticipation(session);
        }

        var battle1 = server.RunMatchmaking().Battle!;
        server.StopParticipation(p1);
        server.StopParticipation(p2);
        var battle2 = server.RunMatchmaking().Battle!;

        server.StartBattle(battle1.BattleId);
        server.StartBattle(battle2.BattleId);

        var observer1 = new RecordingObserver();
        var observer2 = new RecordingObserver();
        var sub1 = server.SubscribeToBattle(battle1.BattleId, observer1);
        using var sub2 = server.SubscribeToBattle(battle2.BattleId, observer2);

        Assert.Equal(battle1.BattleId, sub1.BattleId);
        Assert.Equal(0, sub1.InitialSnapshot.Step);
        Assert.Equal(2, sub1.InitialSnapshot.Ships.Count);
        Assert.Equal(battle2.BattleId, sub2.BattleId);
        Assert.Equal(0, sub2.InitialSnapshot.Step);

        server.ExecuteBattleTurn(battle1.BattleId);

        var firstUpdate = Assert.Single(observer1.Updates);
        Assert.Equal(battle1.BattleId, firstUpdate.BattleId);
        Assert.Equal(1, firstUpdate.Snapshot.Step);
        Assert.NotEmpty(firstUpdate.NewEvents);
        Assert.Empty(observer2.Updates);

        sub1.Dispose();
        sub1.Dispose();

        server.ExecuteBattleTurn(battle1.BattleId);
        Assert.Single(observer1.Updates);

        server.ExecuteBattleTurn(battle2.BattleId);
        Assert.Single(observer2.Updates);
        Assert.Equal(battle2.BattleId, observer2.Updates[0].BattleId);
    }

    internal sealed class RecordingObserver : IBattleObserver
    {
        public List<BattleUpdate> Updates { get; } = [];

        public void OnUpdate(BattleUpdate update) => Updates.Add(update);
    }
}
