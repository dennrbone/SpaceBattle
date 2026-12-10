namespace SpaceBattle.Core;

public interface IRatingGapPolicy
{
    bool RequiresProposal(RuleSet ruleSet, int firstRating, int secondRating);
}
