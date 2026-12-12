using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class MatchmakingAndServerTests
{
    [Fact]
    public void PinsVersionsAndRulesIsolatesConcurrentBattlesAndContinuesAfterStoppingParticipation()
    {
        var server = new SpaceBattleServer();
        server.RegisterRuleSet(CreateDuelRule("duel-a"));
        server.RegisterRuleSet(CreateDuelRule("duel-b"));

        var alice = server.Login(server.RegisterPlayer("alice", "pw", 1000).Login, "pw");
        var bob = server.Login(server.RegisterPlayer("bob", "pw", 1000).Login, "pw");
        var carol = server.Login(server.RegisterPlayer("carol", "pw", 1000).Login, "pw");

        var aliceV1 = server.UploadProgram(alice, CSharpProgramRuntime.DefaultLanguage, ValidFireProgram);
        var bobV1 = server.UploadProgram(bob, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        var carolV1 = server.UploadProgram(carol, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);

        server.SelectRules(alice, ["duel-a"]);
        server.SelectRules(bob, ["duel-a"]);
        server.ActivateParticipation(alice, aliceV1.VersionId);
        server.ActivateParticipation(bob, bobV1.VersionId);

        var battle1 = server.RunMatchmaking().Battle!;

        var aliceV2 = server.UploadProgram(alice, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        server.SelectRules(alice, ["duel-b"]);
        server.ActivateParticipation(alice, aliceV2.VersionId);
        server.SelectRules(carol, ["duel-b"]);
        server.ActivateParticipation(carol, carolV1.VersionId);
        server.StopParticipation(bob);

        var battle2 = server.RunMatchmaking().Battle!;
        Assert.Equal("duel-b", battle2.RuleSetId);
        Assert.Equal(aliceV2.VersionId, battle2.Player1VersionId);

        var pinnedBattle1 = server.GetBattle(battle1.BattleId);
        Assert.Equal(("duel-a", aliceV1.VersionId, bobV1.VersionId),
            (pinnedBattle1.RuleSetId, pinnedBattle1.Player1VersionId, pinnedBattle1.Player2VersionId));
        Assert.Equal(2, server.GetPlayerBattles(alice.PlayerId).Count);
        Assert.Single(server.GetPlayerBattles(bob.PlayerId));

        server.StopParticipation(alice);
        server.StopParticipation(carol);
        Assert.Equal(MatchmakingKind.NoMatch, server.RunMatchmaking().Kind);

        server.StartBattle(battle1.BattleId);
        server.StartBattle(battle2.BattleId);

        var turnBattle2 = server.ExecuteBattleTurn(battle2.BattleId);
        Assert.Equal(BattleStatus.InProgress, turnBattle2.Status);
        Assert.Equal(AssignedBattleState.Running, server.GetBattle(battle1.BattleId).State);

        var battle1Result = server.RunBattleToCompletion(battle1.BattleId);
        Assert.Equal((BattleStatus.Won, alice.PlayerId), (battle1Result.Outcome, battle1Result.WinnerPlayerId));
        Assert.Equal(AssignedBattleState.Running, server.GetBattle(battle2.BattleId).State);
    }

    [Fact]
    public void HandlesProgramCrashAndNullOrdersDuringBattleAndDisposesFirstSessionOnLaunchFailure()
    {
        const string crashOnStep1 = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            using SpaceBattle.Core;

            public sealed class CrashLaterAgent : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
                {
                    if (snapshot.Step == 1)
                        throw new InvalidOperationException("turn crash");

                    var ship = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                    return [BattleOrder.RotateClockwise(playerId, ship.ShipId)];
                }
            }
            """;

        const string nullOnStep1 = """
            using System.Collections.Generic;
            using System.Linq;
            using SpaceBattle.Core;

            public sealed class NullLaterAgent : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
                {
                    if (snapshot.Step == 1)
                        return null!;

                    var ship = snapshot.Ships.First(s => s.PlayerId == playerId && s.IsActive);
                    return [BattleOrder.RotateClockwise(playerId, ship.ShipId)];
                }
            }
            """;

        var server = new SpaceBattleServer();
        server.RegisterRuleSet(CreateDuelRule("duel"));

        var p1 = server.Login(server.RegisterPlayer("p1", "pw", 1000).Login, "pw");
        var p2 = server.Login(server.RegisterPlayer("p2", "pw", 1000).Login, "pw");
        server.UploadProgram(p1, CSharpProgramRuntime.DefaultLanguage, crashOnStep1);
        server.UploadProgram(p2, CSharpProgramRuntime.DefaultLanguage, nullOnStep1);
        server.SelectRules(p1, ["duel"]);
        server.SelectRules(p2, ["duel"]);
        server.ActivateParticipation(p1);
        server.ActivateParticipation(p2);

        var battle = server.RunMatchmaking().Battle!;
        server.StartBattle(battle.BattleId);
        server.ExecuteBattleTurn(battle.BattleId);
        var resilientTurn = server.ExecuteBattleTurn(battle.BattleId);
        Assert.Equal(2, resilientTurn.Step);
        Assert.Equal(BattleStatus.InProgress, resilientTurn.Status);

        var failingRuntime = new FlakyRuntime();
        var flakyServer = new SpaceBattleServer(failingRuntime);
        flakyServer.RegisterRuleSet(CreateDuelRule("duel"));
        var a = flakyServer.Login(flakyServer.RegisterPlayer("a", "pw", 1000).Login, "pw");
        var b = flakyServer.Login(flakyServer.RegisterPlayer("b", "pw", 1000).Login, "pw");
        flakyServer.UploadProgram(a, "C#/.NET", "first");
        flakyServer.UploadProgram(b, "C#/.NET", "second");
        flakyServer.SelectRules(a, ["duel"]);
        flakyServer.SelectRules(b, ["duel"]);
        flakyServer.ActivateParticipation(a);
        flakyServer.ActivateParticipation(b);

        var firstBattle = flakyServer.RunMatchmaking().Battle!;
        failingRuntime.FailOnSource = "first";
        Assert.Throws<InvalidOperationException>(() => flakyServer.StartBattle(firstBattle.BattleId));

        failingRuntime.FailOnSource = "second";
        failingRuntime.DisposedCount = 0;
        Assert.Throws<InvalidOperationException>(() => flakyServer.StartBattle(firstBattle.BattleId));
        Assert.Equal(1, failingRuntime.DisposedCount);
    }

    private sealed class FlakyRuntime : IProgramRuntime
    {
        public string? FailOnSource { get; set; }
        public int DisposedCount { get; set; }
        public IReadOnlySet<string> SupportedLanguages { get; } = new HashSet<string>(["C#/.NET"]);

        public ProgramLaunchResult Launch(string language, string sourceCode)
        {
            if (sourceCode == FailOnSource)
                return ProgramLaunchResult.Failure(["Simulated launch failure."]);

            return ProgramLaunchResult.Success(new StubSession(() => DisposedCount++));
        }

        private sealed class StubSession(Action onDispose) : IPlayerProgramSession
        {
            public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) => [];
            public void Dispose() => onDispose();
        }
    }

    private sealed class NoopObserver : IBattleObserver
    {
        public void OnUpdate(BattleUpdate update)
        {
        }
    }
}
