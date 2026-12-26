namespace SpaceBattle.Core;

public sealed partial class SpaceBattleServer
{
    public ProposalDecision AcceptProposal(AuthSession session, int proposalId, bool singleMatchPerEntry = false)
    {
        var playerId = RequirePlayerId(session);
        var proposal = proposals[proposalId];
        if (proposal.Status != ProposalStatus.Pending || !proposal.Involves(playerId))
            throw new InvalidOperationException("Proposal is not pending for this player.");

        if (playerId == proposal.Player1Id)
            proposal.Player1Accepted = true;
        else
            proposal.Player2Accepted = true;

        if (!proposal.Player1Accepted || !proposal.Player2Accepted)
            return new ProposalDecision(proposal.ToModel(), null);

        proposal.Status = ProposalStatus.Accepted;
        var assigned = AssignBattle(
            proposal.RuleSet,
            proposal.Player1Id,
            proposal.Player1VersionId,
            proposal.Player2Id,
            proposal.Player2VersionId,
            singleMatchPerEntry);
        return new ProposalDecision(proposal.ToModel(), assigned.ToInfo());
    }

    public BattleProposal DeclineProposal(AuthSession session, int proposalId)
    {
        var playerId = RequirePlayerId(session);
        var proposal = proposals[proposalId];
        if (proposal.Status != ProposalStatus.Pending || !proposal.Involves(playerId))
            throw new InvalidOperationException("Proposal is not pending for this player.");

        proposal.Status = ProposalStatus.Declined;
        declinedPairs.Add(PairKey(proposal.Player1Id, proposal.Player2Id));
        return proposal.ToModel();
    }

    public BattleProposal GetProposal(int proposalId) => proposals[proposalId].ToModel();

    public BattleProposal? GetPendingProposal(int playerId) =>
        proposals.Values.FirstOrDefault(proposal => proposal.Status == ProposalStatus.Pending && proposal.Involves(playerId))
            ?.ToModel();

    private sealed class ProposalState(
        int proposalId,
        RuleSet ruleSet,
        int player1Id,
        int player1VersionId,
        int player2Id,
        int player2VersionId)
    {
        public int ProposalId { get; } = proposalId;
        public RuleSet RuleSet { get; } = ruleSet;
        public int Player1Id { get; } = player1Id;
        public int Player1VersionId { get; } = player1VersionId;
        public int Player2Id { get; } = player2Id;
        public int Player2VersionId { get; } = player2VersionId;
        public ProposalStatus Status { get; set; } = ProposalStatus.Pending;
        public bool Player1Accepted { get; set; }
        public bool Player2Accepted { get; set; }

        public bool Involves(int playerId) => playerId == Player1Id || playerId == Player2Id;

        public BattleProposal ToModel() => new(
            ProposalId,
            RuleSet.Id,
            Player1Id,
            Player1VersionId,
            Player2Id,
            Player2VersionId,
            Status,
            Player1Accepted,
            Player2Accepted);
    }
}
