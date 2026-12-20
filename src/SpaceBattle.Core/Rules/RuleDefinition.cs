using System.Collections.Immutable;

namespace SpaceBattle.Core;

/// <summary>One shared factory. Only the selected operations belong to the battle.</summary>
public sealed record RuleDefinition(string Key, Func<BattleConfig, string> DefaultJson)
{
    public ImmutableArray<Type> Arguments { get; init; } = [typeof(IGameItem)];
    public ImmutableArray<string> Dependencies { get; init; } = [];
    public ImmutableDictionary<string, int> Required { get; init; } = ImmutableDictionary<string, int>.Empty;
    public ImmutableArray<string> Allowed { get; init; } = [];
    /// <summary>Operations explicitly allowed to take just the leading arguments of this rule.</summary>
    public ImmutableArray<string> Projections { get; init; } = [];
    public Func<BattleConfig, string?> OverrideJson { get; init; } = _ => null;
    public Action<BattleConfig, IReadOnlyList<string>> Validate { get; init; } = (_, _) => { };
    public Func<BattleScope, string, object[], ICommand>? Build { get; init; }
    public bool AllowEmpty { get; init; }

    internal bool OptionalInLegacySnapshot { get; init; }

    internal object Create(BattleScope scope, object[] args)
    {
        CommandSignature.Check(Key, Arguments, args);
        return Build is null ? scope.Resolve<ICommand>("MacroCommand", [.. args, Key]) : Build(scope, Key, args);
    }
}
