using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class MatchmakingAndServerTests
{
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
}
