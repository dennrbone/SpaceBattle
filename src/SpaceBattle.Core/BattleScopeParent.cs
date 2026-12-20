using System.Collections.Immutable;

namespace SpaceBattle.Core;

public sealed record ScopeRegistration(string Key, string Version, BattleScope.Factory Factory);

public sealed record ScopeRegistrationVersion(string Key, string Version);

public sealed record BattleScopeState(string BuiltInVersion, ImmutableArray<ScopeRegistrationVersion> Shared,
    ImmutableArray<ScopeRegistrationVersion> Local);

/// <summary>Publishes shared factories for a group of battles and retains versions for snapshot recovery.</summary>
public sealed class BattleScopeParent
{
    internal BattleScope Shared { get; }
    internal string BuiltInVersion { get; } = "1";

    public BattleScopeParent() => Shared = BattleScope.CreateShared(null);

    /// <summary>The version identifies the complete set of host extensions on every participating node.</summary>
    public BattleScopeParent(string version, Action<BattleScope> configure)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        ArgumentNullException.ThrowIfNull(configure);
        BuiltInVersion = $"1:{version}";
        Shared = BattleScope.CreateShared(configure);
    }

    private readonly object gate = new();
    private readonly Dictionary<(string Key, string Version), ScopeRegistration> catalog = new();
    private ImmutableDictionary<string, ScopeRegistration> current =
        ImmutableDictionary.Create<string, ScopeRegistration>(StringComparer.Ordinal, ReferenceEqualityComparer.Instance);

    internal static BattleScopeParent Default { get; } = new();

    internal ImmutableDictionary<string, ScopeRegistration> Current => Volatile.Read(ref current);

    /// <summary>Publishes a batch for subsequent quanta. Each key and version identifies one immutable implementation.</summary>
    public void Update(params ScopeRegistration[] registrations)
    {
        lock (gate)
        {
            var next = current.ToBuilder();
            var keys = new HashSet<string>(StringComparer.Ordinal);
            foreach (var registration in registrations)
            {
                ArgumentNullException.ThrowIfNull(registration);
                ArgumentException.ThrowIfNullOrWhiteSpace(registration.Key);
                ArgumentException.ThrowIfNullOrWhiteSpace(registration.Version);
                ArgumentNullException.ThrowIfNull(registration.Factory);
                if (registration.Key is "Ioc.Register" or "Scopes.Current" or "Scopes.Current.Set" ||
                    !keys.Add(registration.Key))
                    throw new ArgumentException($"Cannot publish Scope key '{registration.Key}' in this batch.");
                if (catalog.TryGetValue((registration.Key, registration.Version), out var known) &&
                    known.Factory != registration.Factory)
                    throw new ArgumentException($"Scope key '{registration.Key}' version '{registration.Version}' already has a factory.");
                next[registration.Key] = registration with { };
            }

            foreach (var registration in registrations)
                catalog[(registration.Key, registration.Version)] = registration;
            Volatile.Write(ref current, next.ToImmutable());
        }
    }

    internal ImmutableDictionary<string, ScopeRegistration> Restore(ImmutableArray<ScopeRegistrationVersion> saved,
        out ImmutableDictionary<string, ScopeRegistration> observed)
    {
        var result = ImmutableDictionary.CreateBuilder<string, ScopeRegistration>();
        lock (gate)
        {
            observed = current;
            GameState.Require(!saved.IsDefault, "Missing shared Scope registrations.");
            foreach (var entry in saved)
            {
                GameState.Require(entry is not null, "Missing shared Scope registration.");
                GameState.Require(catalog.TryGetValue((entry.Key, entry.Version), out var registration),
                    $"Scope key '{entry.Key}' version '{entry.Version}' is unavailable.");
                GameState.Require(result.TryAdd(entry.Key, registration), $"Duplicate Scope key '{entry.Key}'.");
            }
        }
        return result.ToImmutable();
    }
}
