namespace SpaceBattle.Core;

public sealed partial class SpaceBattleServer
{
    public void SelectRules(AuthSession session, IReadOnlyCollection<string> ruleSetIds)
    {
        var playerId = RequirePlayerId(session);
        if (ruleSetIds.Count == 0 || ruleSetIds.Any(id => !ruleSets.ContainsKey(id)))
            throw new ArgumentException("At least one registered rule set must be selected.", nameof(ruleSetIds));

        selectedRules[playerId] = new HashSet<string>(ruleSetIds, StringComparer.Ordinal);
    }

    public void ActivateParticipation(AuthSession session, int? programVersionId = null)
    {
        var playerId = RequirePlayerId(session);
        if (!selectedRules.TryGetValue(playerId, out var allowedRules))
            throw new InvalidOperationException("Player must select allowed rules before activating participation.");

        var version = ResolveAdmittedVersion(playerId, programVersionId);
        ClearDeclinedPairs(playerId);
        activeEntries[playerId] = new MatchmakingEntry(
            playerId,
            version.VersionId,
            allowedRules.OrderBy(id => id, StringComparer.Ordinal).ToArray());
    }

    public void StopParticipation(AuthSession session)
    {
        var playerId = RequirePlayerId(session);
        activeEntries.Remove(playerId);
        ClearDeclinedPairs(playerId);
        foreach (var proposal in proposals.Values.Where(p => p.Status == ProposalStatus.Pending && p.Involves(playerId)))
            proposal.Status = ProposalStatus.Cancelled;
    }

    public IReadOnlyCollection<string> GetSelectedRules(int playerId) =>
        selectedRules.GetValueOrDefault(playerId)?.ToArray() ?? [];

    public bool IsParticipating(int playerId) => activeEntries.ContainsKey(playerId);

    public MatchmakingOutcome RunMatchmaking(bool singleMatchPerEntry = false)
    {
        var busyPlayers = proposals.Values
            .Where(proposal => proposal.Status == ProposalStatus.Pending)
            .SelectMany(proposal => new[] { proposal.Player1Id, proposal.Player2Id })
            .ToHashSet();

        var candidates = activeEntries.Values
            .Where(entry => !busyPlayers.Contains(entry.PlayerId))
            .OrderBy(entry => entry.PlayerId)
            .ToArray();

        MatchCandidate? best = null;
        for (var i = 0; i < candidates.Length; i++)
        {
            for (var j = i + 1; j < candidates.Length; j++)
            {
                var first = candidates[i];
                var second = candidates[j];
                var commonRuleId = first.AllowedRuleSetIds.FirstOrDefault(id => second.AllowedRuleSetIds.Contains(id));
                if (commonRuleId is null)
                    continue;

                var previouslyDeclined = declinedPairs.Contains(PairKey(first.PlayerId, second.PlayerId));
                if (singleMatchPerEntry && previouslyDeclined)
                    continue;

                var candidate = new MatchCandidate(
                    first,
                    second,
                    ruleSets[commonRuleId],
                    previouslyDeclined,
                    CountPreviousMatches(first.PlayerId, second.PlayerId),
                    Math.Abs(players[first.PlayerId].Rating - players[second.PlayerId].Rating));

                if (best is null || candidate.IsBetterThan(best))
                    best = candidate;
            }
        }

        if (best is null)
            return new MatchmakingOutcome(MatchmakingKind.NoMatch, null, null);

        if (ratingGapPolicy.RequiresProposal(best.RuleSet, players[best.First.PlayerId].Rating, players[best.Second.PlayerId].Rating))
        {
            var proposal = new ProposalState(
                nextProposalId++,
                best.RuleSet,
                best.First.PlayerId,
                best.First.ProgramVersionId,
                best.Second.PlayerId,
                best.Second.ProgramVersionId);
            proposals.Add(proposal.ProposalId, proposal);
            return new MatchmakingOutcome(MatchmakingKind.Proposed, proposal.ToModel(), null);
        }

        var assigned = AssignBattle(
            best.RuleSet,
            best.First.PlayerId,
            best.First.ProgramVersionId,
            best.Second.PlayerId,
            best.Second.ProgramVersionId,
            singleMatchPerEntry);
        return new MatchmakingOutcome(MatchmakingKind.Assigned, null, assigned.ToInfo());
    }

    internal int CountPreviousMatches(int firstPlayerId, int secondPlayerId)
    {
        var (min, max) = PairKey(firstPlayerId, secondPlayerId);
        return history.Count(record =>
            Math.Min(record.Player1Id, record.Player2Id) == min
            && Math.Max(record.Player1Id, record.Player2Id) == max);
    }

    private static (int MinId, int MaxId) PairKey(int firstPlayerId, int secondPlayerId) =>
        (Math.Min(firstPlayerId, secondPlayerId), Math.Max(firstPlayerId, secondPlayerId));

    private void ClearDeclinedPairs(int playerId) =>
        declinedPairs.RemoveWhere(pair => pair.MinId == playerId || pair.MaxId == playerId);

    private BattleHost AssignBattle(
        RuleSet ruleSet,
        int player1Id,
        int player1VersionId,
        int player2Id,
        int player2VersionId,
        bool singleMatchPerEntry)
    {
        var battleId = nextBattleId++;
        var pinnedConfig = ruleSet.CreateBattleConfig(player1Id, player2Id);
        var host = new BattleHost(
            battleId,
            ruleSet.Id,
            pinnedConfig,
            player1Id,
            programVersions[player1VersionId],
            player2Id,
            programVersions[player2VersionId]);
        battles.Add(battleId, host);
        if (singleMatchPerEntry)
        {
            activeEntries.Remove(player1Id);
            activeEntries.Remove(player2Id);
        }

        return host;
    }

    private sealed record MatchmakingEntry(int PlayerId, int ProgramVersionId, string[] AllowedRuleSetIds);

    private sealed record MatchCandidate(
        MatchmakingEntry First,
        MatchmakingEntry Second,
        RuleSet RuleSet,
        bool PreviouslyDeclined,
        int PreviousMatches,
        int RatingDiff)
    {
        public bool IsBetterThan(MatchCandidate other) =>
            PreviouslyDeclined != other.PreviouslyDeclined
                ? !PreviouslyDeclined
                : PreviousMatches != other.PreviousMatches
                    ? PreviousMatches < other.PreviousMatches
                    : RatingDiff < other.RatingDiff;
    }
}
