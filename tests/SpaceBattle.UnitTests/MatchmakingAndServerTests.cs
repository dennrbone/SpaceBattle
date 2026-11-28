using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class MatchmakingAndServerTests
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
    public void RegistersLogsInAndValidatesRealCSharpProgramsForAdmissionOrRejection()
    {
        var runtime = new CSharpProgramRuntime();
        Assert.Contains(CSharpProgramRuntime.DefaultLanguage, runtime.SupportedLanguages);

        var server = new SpaceBattleServer(runtime);
        var account = server.RegisterPlayer("alice", "secret", 1050);
        Assert.Equal(("alice", 1050), (account.Login, account.Rating));
        Assert.Equal(account, server.GetPlayer(account.PlayerId));

        var session = server.Login("alice", "secret");
        Assert.Equal((account.PlayerId, "alice"), (session.PlayerId, session.Login));

        var admitted = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, ValidMoveProgram);
        Assert.Equal(ProgramStatus.Admitted, admitted.Status);
        Assert.Empty(admitted.RejectionReasons);
        Assert.Equal(admitted, server.GetProgramVersion(admitted.VersionId));

        var wrongLanguage = server.UploadProgram(session, "Python", "print('hi')");
        Assert.Equal(ProgramStatus.Rejected, wrongLanguage.Status);
        Assert.Contains("Unsupported language", wrongLanguage.RejectionReasons[0]);

        var emptySource = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, "   ");
        Assert.Equal(ProgramStatus.Rejected, emptySource.Status);
        Assert.Contains("empty", emptySource.RejectionReasons[0]);

        var compileError = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, "public class Broken {");
        Assert.Equal(ProgramStatus.Rejected, compileError.Status);
        Assert.NotEmpty(compileError.RejectionReasons);

        var missingContractType = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, """
            using System.Collections.Generic;
            using SpaceBattle.Core;
            public abstract class AbstractAgent : IPlayerProgram
            {
                public abstract IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot);
            }
            public sealed class NoDefaultCtorAgent(int x) : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) => [];
            }
            public sealed class UnrelatedClass;
            """);
        Assert.Equal(ProgramStatus.Rejected, missingContractType.Status);
        Assert.Contains("IPlayerProgram", missingContractType.RejectionReasons[0]);

        var ctorThrows = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, """
            using System;
            using System.Collections.Generic;
            using SpaceBattle.Core;
            public sealed class CrashingCtor : IPlayerProgram
            {
                public CrashingCtor() => throw new InvalidOperationException("startup boom");
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) => [];
            }
            """);
        Assert.Equal(ProgramStatus.Rejected, ctorThrows.Status);
        Assert.Contains("startup boom", ctorThrows.RejectionReasons[0]);

        var runtimeThrows = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, """
            using System;
            using System.Collections.Generic;
            using SpaceBattle.Core;
            public sealed class CrashingDecide : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) =>
                    throw new InvalidOperationException("decide boom");
            }
            """);
        Assert.Equal(ProgramStatus.Rejected, runtimeThrows.Status);
        Assert.Contains("decide boom", runtimeThrows.RejectionReasons[0]);

        var nullOrders = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, """
            using System.Collections.Generic;
            using SpaceBattle.Core;
            public sealed class NullOrdersAgent : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) => null!;
            }
            """);
        Assert.Equal(ProgramStatus.Rejected, nullOrders.Status);
        Assert.Contains("null", nullOrders.RejectionReasons[0]);

        var foreignOrder = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, """
            using System.Collections.Generic;
            using SpaceBattle.Core;
            public sealed class CheatPlayerAgent : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) =>
                    [BattleOrder.Move(999, 10)];
            }
            """);
        Assert.Equal(ProgramStatus.Rejected, foreignOrder.Status);
        Assert.Contains("contract", foreignOrder.RejectionReasons[0]);

        var foreignShip = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, """
            using System.Collections.Generic;
            using SpaceBattle.Core;
            public sealed class CheatShipAgent : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot) =>
                    [BattleOrder.Move(playerId, 20)];
            }
            """);
        Assert.Equal(ProgramStatus.Rejected, foreignShip.Status);
        Assert.Contains("contract", foreignShip.RejectionReasons[0]);

        Assert.Equal(10, server.GetPlayerPrograms(account.PlayerId).Count);
    }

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

    [Fact]
    public void OffersProposalOnFiftyPercentRatingGapAndReturnsActivePlayersAfterDecline()
    {
        var server = new SpaceBattleServer();
        server.RegisterRuleSet(CreateDuelRule("ranked-gap", allowDecline: true, maxGap: 0.5));

        var veteran = server.Login(server.RegisterPlayer("veteran", "pw", 1000).Login, "pw");
        var rookie = server.Login(server.RegisterPlayer("rookie", "pw", 500).Login, "pw");
        var zero1 = server.Login(server.RegisterPlayer("zero1", "pw", 0).Login, "pw");
        var zero2 = server.Login(server.RegisterPlayer("zero2", "pw", 0).Login, "pw");

        var vetV1 = server.UploadProgram(veteran, CSharpProgramRuntime.DefaultLanguage, ValidFireProgram);
        var rookieV1 = server.UploadProgram(rookie, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        server.UploadProgram(zero1, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        server.UploadProgram(zero2, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);

        server.SelectRules(veteran, ["ranked-gap"]);
        server.SelectRules(rookie, ["ranked-gap"]);
        server.ActivateParticipation(veteran, vetV1.VersionId);
        server.ActivateParticipation(rookie, rookieV1.VersionId);

        var firstMatch = server.RunMatchmaking();
        Assert.Equal(MatchmakingKind.Proposed, firstMatch.Kind);
        Assert.Null(firstMatch.Battle);
        var proposal = firstMatch.Proposal!;
        Assert.Equal(("ranked-gap", veteran.PlayerId, vetV1.VersionId, rookie.PlayerId, rookieV1.VersionId),
            (proposal.RuleSetId, proposal.Player1Id, proposal.Player1VersionId, proposal.Player2Id, proposal.Player2VersionId));
        Assert.Equal((ProposalStatus.Pending, false, false),
            (proposal.Status, proposal.Player1Accepted, proposal.Player2Accepted));
        Assert.Equal(proposal, server.GetProposal(proposal.ProposalId));
        Assert.Equal(MatchmakingKind.NoMatch, server.RunMatchmaking().Kind);

        var declined = server.DeclineProposal(veteran, proposal.ProposalId);
        Assert.Equal(ProposalStatus.Declined, declined.Status);

        var secondMatch = server.RunMatchmaking();
        Assert.Equal(MatchmakingKind.Proposed, secondMatch.Kind);
        var secondProposal = secondMatch.Proposal!;

        var halfAccepted = server.AcceptProposal(rookie, secondProposal.ProposalId);
        Assert.Null(halfAccepted.Battle);
        Assert.False(halfAccepted.Proposal.Player1Accepted);
        Assert.True(halfAccepted.Proposal.Player2Accepted);

        var bothAccepted = server.AcceptProposal(veteran, secondProposal.ProposalId);
        Assert.Equal(ProposalStatus.Accepted, bothAccepted.Proposal.Status);
        Assert.True(bothAccepted.Proposal.Player1Accepted);
        Assert.NotNull(bothAccepted.Battle);
        Assert.Equal((vetV1.VersionId, rookieV1.VersionId),
            (bothAccepted.Battle!.Player1VersionId, bothAccepted.Battle.Player2VersionId));

        server.StopParticipation(veteran);
        server.StopParticipation(rookie);
        server.SelectRules(zero1, ["ranked-gap"]);
        server.SelectRules(zero2, ["ranked-gap"]);
        server.ActivateParticipation(zero1);
        server.ActivateParticipation(zero2);
        Assert.Equal(MatchmakingKind.Assigned, server.RunMatchmaking().Kind);
    }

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
    public void CancelsPendingProposalWhenParticipantStopsParticipation()
    {
        var server = new SpaceBattleServer();
        server.RegisterRuleSet(CreateDuelRule("gap", allowDecline: true, maxGap: 0.5));

        var strong = server.Login(server.RegisterPlayer("strong", "pw", 1200).Login, "pw");
        var weak = server.Login(server.RegisterPlayer("weak", "pw", 400).Login, "pw");
        server.UploadProgram(strong, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        server.UploadProgram(weak, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);

        server.SelectRules(strong, ["gap"]);
        server.SelectRules(weak, ["gap"]);
        server.ActivateParticipation(strong);
        server.ActivateParticipation(weak);

        var proposal = server.RunMatchmaking().Proposal!;
        server.StopParticipation(weak);

        Assert.Equal(ProposalStatus.Cancelled, server.GetProposal(proposal.ProposalId).Status);
        Assert.Throws<InvalidOperationException>(() => server.AcceptProposal(strong, proposal.ProposalId));
        Assert.Throws<InvalidOperationException>(() => server.DeclineProposal(strong, proposal.ProposalId));
    }

    [Fact]
    public void RejectsInvalidServerOperationsAndAuthAttempts()
    {
        var server = new SpaceBattleServer();
        Assert.Throws<ArgumentNullException>(() => server.RegisterRuleSet(null!));
        Assert.Throws<ArgumentException>(() => server.RegisterRuleSet(CreateDuelRule(" ")));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.RegisterRuleSet(CreateDuelRule("bad-low", true, 0)));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.RegisterRuleSet(CreateDuelRule("bad-high", true, 1.5)));
        server.RegisterRuleSet(CreateDuelRule("standard", allowDecline: true, maxGap: 0.5));

        Assert.Throws<ArgumentException>(() => server.RegisterPlayer("", "pw"));
        Assert.Throws<ArgumentException>(() => server.RegisterPlayer("u1", " "));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.RegisterPlayer("u1", "pw", -1));

        var p1 = server.RegisterPlayer("u1", "pw", 1000);
        var p2 = server.RegisterPlayer("u2", "pw", 400);
        var p3 = server.RegisterPlayer("u3", "pw", 1000);
        Assert.Throws<InvalidOperationException>(() => server.RegisterPlayer("U1", "pw"));
        Assert.Throws<UnauthorizedAccessException>(() => server.Login("missing", "pw"));
        Assert.Throws<UnauthorizedAccessException>(() => server.Login("u1", "wrong"));

        var s1 = server.Login("u1", "pw");
        var s2 = server.Login("u2", "pw");
        var s3 = server.Login("u3", "pw");
        var fakeSession = new AuthSession(Guid.NewGuid(), p1.PlayerId, "u1");
        var mismatchedSession = new AuthSession(s1.Token, p2.PlayerId, "u2");
        Assert.Throws<UnauthorizedAccessException>(() => server.SelectRules(fakeSession, ["standard"]));
        Assert.Throws<UnauthorizedAccessException>(() => server.SelectRules(mismatchedSession, ["standard"]));

        Assert.Throws<ArgumentException>(() => server.SelectRules(s1, []));
        Assert.Throws<ArgumentException>(() => server.SelectRules(s1, ["unknown"]));
        Assert.Throws<InvalidOperationException>(() => server.ActivateParticipation(s1));

        server.SelectRules(s1, ["standard"]);
        Assert.Throws<InvalidOperationException>(() => server.ActivateParticipation(s1));

        var rejected = server.UploadProgram(s1, "Ruby", "");
        var v1 = server.UploadProgram(s1, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        var v2 = server.UploadProgram(s2, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        server.UploadProgram(s3, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);

        Assert.Throws<InvalidOperationException>(() => server.ActivateParticipation(s1, 999));
        Assert.Throws<InvalidOperationException>(() => server.ActivateParticipation(s1, v2.VersionId));
        Assert.Throws<InvalidOperationException>(() => server.ActivateParticipation(s1, rejected.VersionId));

        server.ActivateParticipation(s1, v1.VersionId);
        server.SelectRules(s2, ["standard"]);
        server.ActivateParticipation(s2, v2.VersionId);

        var proposal = server.RunMatchmaking().Proposal!;
        Assert.Throws<InvalidOperationException>(() => server.AcceptProposal(s3, proposal.ProposalId));
        Assert.Throws<InvalidOperationException>(() => server.DeclineProposal(s3, proposal.ProposalId));

        server.AcceptProposal(s1, proposal.ProposalId);
        var battle = server.AcceptProposal(s2, proposal.ProposalId).Battle!;

        Assert.Throws<ArgumentNullException>(() => server.SubscribeToBattle(battle.BattleId, null!));
        Assert.Throws<InvalidOperationException>(() => server.SubscribeToBattle(battle.BattleId, new NoopObserver()));
        Assert.Throws<InvalidOperationException>(() => server.ExecuteBattleTurn(battle.BattleId));
        Assert.Throws<InvalidOperationException>(() => server.CompleteBattle(battle.BattleId));

        server.StartBattle(battle.BattleId);
        Assert.Throws<InvalidOperationException>(() => server.StartBattle(battle.BattleId));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.RunBattleToCompletion(battle.BattleId, 0));
        Assert.Throws<InvalidOperationException>(() => server.RunBattleToCompletion(battle.BattleId, 1));
    }

    [Fact]
    public void PrefersUndecidedPairAmongThreePlayersAfterDeclineAndSupportsFallbackReproposal()
    {
        var server = new SpaceBattleServer();
        server.RegisterRuleSet(CreateDuelRule("gap", allowDecline: true, maxGap: 0.5));

        var veteran = server.Login(server.RegisterPlayer("veteran", "pw", 1000).Login, "pw");
        var rookie1 = server.Login(server.RegisterPlayer("rookie1", "pw", 500).Login, "pw");
        var rookie2 = server.Login(server.RegisterPlayer("rookie2", "pw", 400).Login, "pw");

        foreach (var session in new[] { veteran, rookie1, rookie2 })
        {
            server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
            server.SelectRules(session, ["gap"]);
            server.ActivateParticipation(session);
        }

        var first = server.RunMatchmaking();
        Assert.Equal(MatchmakingKind.Assigned, first.Kind);
        Assert.Equal((rookie1.PlayerId, rookie2.PlayerId), (first.Battle!.Player1Id, first.Battle.Player2Id));

        server.StopParticipation(rookie2);
        var proposal1 = server.RunMatchmaking().Proposal!;
        Assert.Equal((veteran.PlayerId, rookie1.PlayerId), (proposal1.Player1Id, proposal1.Player2Id));
        server.DeclineProposal(veteran, proposal1.ProposalId);

        var rookie3 = server.Login(server.RegisterPlayer("rookie3", "pw", 350).Login, "pw");
        server.UploadProgram(rookie3, CSharpProgramRuntime.DefaultLanguage, ValidRotateProgram);
        server.SelectRules(rookie3, ["gap"]);
        server.ActivateParticipation(rookie3);

        var second = server.RunMatchmaking();
        Assert.NotEqual((veteran.PlayerId, rookie1.PlayerId),
            second.Kind == MatchmakingKind.Proposed
                ? (second.Proposal!.Player1Id, second.Proposal.Player2Id)
                : (second.Battle!.Player1Id, second.Battle.Player2Id));

        server.StopParticipation(rookie3);
        server.ActivateParticipation(rookie1);
        var reoffered = server.RunMatchmaking().Proposal!;
        Assert.Equal((veteran.PlayerId, rookie1.PlayerId), (reoffered.Player1Id, reoffered.Player2Id));
        server.DeclineProposal(veteran, reoffered.ProposalId);
        server.StopParticipation(veteran);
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
