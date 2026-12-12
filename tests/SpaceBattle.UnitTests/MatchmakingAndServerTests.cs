using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class MatchmakingAndServerTests
{
    internal const string ValidRotateProgram = """
        using System.Collections.Generic;
        using System.Linq;
        using SpaceBattle.Core;

        public sealed class RotateAgent : IPlayerProgram
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
            {
                var ship = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                return [BattleOrder.RotateClockwise(playerId, ship.ShipId)];
            }
        }
        """;

    internal const string ValidFireProgram = """
        using System.Collections.Generic;
        using System.Linq;
        using SpaceBattle.Core;

        public sealed class FireAgent : IPlayerProgram
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
            {
                var ship = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                return [BattleOrder.Fire(playerId, ship.ShipId)];
            }
        }
        """;

    internal const string ValidMoveProgram = """
        using System.Collections.Generic;
        using System.Linq;
        using SpaceBattle.Core;

        public sealed class MoveAgent : IPlayerProgram
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
            {
                var ship = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                return [BattleOrder.Move(playerId, ship.ShipId)];
            }
        }
        """;

    internal static RuleSet CreateDuelRule(
        string id,
        bool allowDecline = false,
        double maxGap = 0.5,
        ShipCollisionBehavior collision = ShipCollisionBehavior.Destroy) =>
        new(
            id,
            $"Rule {id}",
            (p1, p2) => new BattleConfig
            {
                Width = 6,
                Height = 6,
                ShipSpeed = 1,
                RocketSpeed = 2,
                RocketAmmoCost = 1,
                ShipCollisionBehavior = collision,
                InitialShips =
                [
                    new ShipSpawn(10, p1, new(1, 2), 0d, Fuel: 5, Rockets: 2),
                    new ShipSpawn(20, p2, new(3, 2), Math.PI, Fuel: 5, Rockets: 2)
                ]
            },
            allowDecline,
            maxGap);

    [Fact]
    public void AutoAssignsClosestRatedCompatiblePlayersWithoutConfirmation()
    {
        var server = new SpaceBattleServer();
        var standard = CreateDuelRule("standard");
        Assert.Equal("Rule standard", standard.Name);
        server.RegisterRuleSet(standard);
        server.RegisterRuleSet(CreateDuelRule("other"));

        var alice = server.Login(server.RegisterPlayer("alice", "pw", 1000).Login, "pw");
        var bob = server.Login(server.RegisterPlayer("bob", "pw", 1300).Login, "pw");
        var charlie = server.Login(server.RegisterPlayer("charlie", "pw", 1020).Login, "pw");
        var dave = server.Login(server.RegisterPlayer("dave", "pw", 1005).Login, "pw");

        server.UploadProgram(alice, CSharpProgramRuntime.DefaultLanguage, ValidMoveProgram);
        server.UploadProgram(bob, CSharpProgramRuntime.DefaultLanguage, ValidMoveProgram);
        server.UploadProgram(charlie, CSharpProgramRuntime.DefaultLanguage, ValidMoveProgram);
        server.UploadProgram(dave, CSharpProgramRuntime.DefaultLanguage, ValidMoveProgram);

        server.SelectRules(alice, ["standard"]);
        server.ActivateParticipation(alice);
        Assert.Equal(MatchmakingKind.NoMatch, server.RunMatchmaking().Kind);

        server.SelectRules(dave, ["other"]);
        server.ActivateParticipation(dave);
        Assert.Equal(MatchmakingKind.NoMatch, server.RunMatchmaking().Kind);

        server.SelectRules(bob, ["standard"]);
        server.SelectRules(charlie, ["standard"]);
        server.ActivateParticipation(bob);
        server.ActivateParticipation(charlie);

        var outcome = server.RunMatchmaking();
        Assert.Equal(MatchmakingKind.Assigned, outcome.Kind);
        Assert.Null(outcome.Proposal);
        var battle = outcome.Battle!;
        Assert.Equal("standard", battle.RuleSetId);
        Assert.Equal((alice.PlayerId, charlie.PlayerId, AssignedBattleState.Assigned),
            (battle.Player1Id, battle.Player2Id, battle.State));
    }
}
