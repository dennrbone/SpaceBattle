using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class BattleScopeTests
{
    [Fact]
    public void CurrentScopeIsThreadLocalAndNestedCommandsRestoreItOnSuccessAndFailure()
    {
        var first = new Battle(new BattleConfig()).Scope;
        var second = new Battle(new BattleConfig()).Scope;
        var setFirst = second.Resolve<ICommand>("Scopes.Current.Set", first);
        Assert.Null(first.Resolve<BattleScope?>("Scopes.Current"));
        setFirst.Execute();
        try
        {
            BattleScope? other = first;
            var thread = new Thread(() => other = first.Resolve<BattleScope?>("Scopes.Current")) { IsBackground = true };
            thread.Start();
            Assert.True(thread.Join(TimeSpan.FromSeconds(5)));
            Assert.Null(other);

            var failure = new InvalidOperationException("Command failed.");
            new InSeparateScopeCommand(second, new ActionCommand(() =>
            {
                Assert.Same(second, first.Resolve<BattleScope>("Scopes.Current"));
                var nested = new InSeparateScopeCommand(first, new ActionCommand(() =>
                {
                    Assert.Same(first, second.Resolve<BattleScope>("Scopes.Current"));
                    throw failure;
                }));
                Assert.Same(failure, Assert.Throws<InvalidOperationException>(nested.Execute));
                Assert.Same(second, BattleScope.Current);
            })).Execute();
            Assert.Same(first, BattleScope.Current);
        }
        finally
        {
            first.Resolve<ICommand>("Scopes.Current.Set", (object?)null).Execute();
        }
        Assert.Null(BattleScope.Current);
    }

    [Fact]
    public void RestoresExactSharedAndLocalVersionsFromSerializedState()
    {
        var source = new BattleScopeParent();
        var destination = new BattleScopeParent();
        var first = new ScopeRegistration("Probe", "north", (_, _) => 1);
        var second = new ScopeRegistration("Probe", "south", (_, _) => 2);
        source.Update(first);
        destination.Update(first);
        destination.Update(second);
        var battle = new Battle(new BattleConfig(), Local, source);
        var snapshot = GameState.Create(1, 1, 2, battle, 2);
        var saved = JsonSerializer.Deserialize<GameState>(JsonSerializer.Serialize(snapshot, GameState.Json), GameState.Json)!;
        Assert.Equal(new ScopeRegistrationVersion("Probe", "north"), Assert.Single(saved.Battle.Scope!.Shared));
        Assert.Equal(new ScopeRegistrationVersion("LocalProbe", "1"), Assert.Single(saved.Battle.Scope.Local));
        Assert.Throws<InvalidDataException>(() => saved.Validate(scopeParent: destination));

        var restored = saved.Restore(null, Local, destination);
        Assert.NotSame(battle.Scope, restored.Scope);
        Assert.Equal(1, restored.Scope.Resolve<int>("Probe"));
        Assert.Equal(3, restored.Scope.Resolve<int>("LocalProbe"));
        destination.Update(new ScopeRegistration("Independent", "1", (_, _) => true));
        restored.Scope.RefreshRegistrations();
        Assert.Equal(1, restored.Scope.Resolve<int>("Probe"));
        Assert.True(restored.Scope.Resolve<bool>("Independent"));
        destination.Update(second);
        restored.Scope.RefreshRegistrations();
        Assert.Equal(2, restored.Scope.Resolve<int>("Probe"));
        Assert.Equal(3, restored.Scope.Resolve<int>("LocalProbe"));

        var manifest = saved.Battle.Scope;
        foreach (var invalid in new[]
        {
            manifest with { BuiltInVersion = "another-engine" },
            manifest with { Shared = default },
            manifest with { Shared = [null!] },
            manifest with { Shared = [manifest.Shared[0], manifest.Shared[0]] },
            manifest with { Shared = [new("Probe", "absent")] },
            manifest with { Local = default },
            manifest with { Local = [new("LocalProbe", "absent")] }
        })
        {
            var incompatible = saved with { Battle = saved.Battle with { Scope = invalid } };
            Assert.Throws<InvalidDataException>(() => incompatible.Restore(null, Local, destination));
        }

        var legacy = saved with { Battle = saved.Battle with { Scope = null } };
        var legacyRestored = legacy.Restore(null, scopeParent: destination);
        Assert.Throws<KeyNotFoundException>(() => legacyRestored.Scope.Resolve<int>("Probe"));

        static void Local(BattleScope scope) => scope.Register("LocalProbe", (_, _) => 3, version: "1");
    }

    [Fact]
    public void InvalidBatchLeavesTheCurrentAndHistoricalRegistrationsIntact()
    {
        var parent = new BattleScopeParent();
        var original = new ScopeRegistration("First", "1", (_, _) => 1);
        var added = new ScopeRegistration("Second", "2", (_, _) => 2);
        parent.Update(original);
        var battle = new Battle(parent, new BattleConfig());
        foreach (var invalid in new[]
        {
            null!,
            added with { Key = " " },
            added with { Version = " " },
            added with { Factory = null! },
            added with { Key = "Ioc.Register" },
            added with { Key = "Scopes.Current" },
            added with { Key = "Scopes.Current.Set" },
            added with { Version = "3" },
            original with { Factory = (_, _) => 900 }
        })
        {
            Assert.ThrowsAny<ArgumentException>(() => parent.Update(added, invalid));
            Assert.Same(original.Factory, parent.Current[original.Key].Factory);
            Assert.False(parent.Current.ContainsKey(added.Key));
        }
        var saved = GameState.Create(1, 1, 2, battle, 2);
        var missing = saved with { Battle = saved.Battle with
        {
            Scope = saved.Battle.Scope! with { Shared = [new(added.Key, added.Version)] }
        } };
        Assert.Throws<InvalidDataException>(() => missing.Validate(scopeParent: parent));

        parent.Update(added);
        battle.Scope.RefreshRegistrations();
        Assert.Equal(1, battle.Scope.Resolve<int>(original.Key));
        Assert.Equal(2, battle.Scope.Resolve<int>(added.Key));
    }
}
