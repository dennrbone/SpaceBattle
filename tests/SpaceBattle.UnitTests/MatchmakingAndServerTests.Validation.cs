using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class MatchmakingAndServerTests
{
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
}
