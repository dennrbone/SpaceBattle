using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class GameItemSerializationTests
{
    internal sealed record Marker(int Number);

    internal static BattleConfig Config => new()
    {
        InitialShips = [new(10, 1, new(1, 1), 0, 5, Rockets: 2), new(20, 2, new(8, 8), Math.PI, 5)]
    };

    internal static BattleScopeParent Extensions(string? version = "1", Func<object, Marker>? decode = null,
        Func<Marker, object>? encode = null) => new("item-tests", scope =>
    {
        if (version is not null)
            scope.RegisterParameter<Marker>("marker", encode ?? (x => x.Number), decode ?? (x => new((int)x)), version);
        scope.RegisterTransientProperty("LocalService");
        scope.RegisterCommand("Commands.Stamp", (active, args) => new ActionCommand(() =>
        {
            var item = (IGameItem)args[0];
            var number = (int)item.GetValue("Shield") + 1;
            item.SetValue("Shield", number);
            item.SetValue("Marker", new Marker(number));
            item.SetValue("LocalService", active.Resolve<GameTransactionManager>("TransactionManager"));
        }), ["Stamp"], [], [typeof(IGameItem)]);
        scope.RegisterRule(new("Stamp", _ => """["Commands.Stamp"]"""));
        scope.RegisterOrder(new("Stamp", "Stamp"));
    });

    internal static Battle PreparedBattle()
    {
        var battle = new Battle(Extensions(), Config);
        var ship = battle.GetGameItem("Ship:10");
        ship.SetValue("Shield", 99);
        ship.SetValue("Armor", 50);
        battle.Submit(new BattleOrder(1, 10, "Stamp"));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Same(battle.Transactions, ship.GetValue("LocalService"));
        return battle;
    }

    private static GameState Snapshot(Battle battle) => GameState.Create(1, 1, 2, battle, 2);

    private static GameState RoundTrip(Battle battle) =>
        JsonSerializer.Deserialize<GameState>(JsonSerializer.SerializeToUtf8Bytes(Snapshot(battle), GameState.Json), GameState.Json)!;

    [Fact]
    public void EveryObjectKeepsItsOwnPropertiesIncludingNewKeysAndTheirExactTypes()
    {
        var parent = Extensions();
        var battle = new Battle(parent, Config with
        {
            MeteoriteSpawnPeriod = 1, MeteoriteSpawns = [new(new(0, 8), 0)]
        });
        battle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        battle.AdvanceStep();
        string[] ids = ["Ship:10", "Ship:20", "Rocket:1", "Meteorite:2"];
        var newKey = Guid.NewGuid().ToString();
        object[] values = [42, long.MaxValue, 2.75, true, "сигнал", new Vector2D(3, -1),
            new PendingRocket(2, new(1, 2), 0.3), new FuelTransferRequest(7), new Marker(14)];
        foreach (var id in ids)
        {
            var item = battle.GetGameItem(id);
            item.SetValue(newKey, id);
            for (var n = 0; n < values.Length; n++)
                item.SetValue($"extra{n}", values[n]);
        }

        var saved = RoundTrip(battle);
        var state = saved.Battle;
        foreach (var properties in new[] { state.Ships[0].Properties, state.Ships[1].Properties,
                     state.Rockets[0].Properties, state.Meteorites[0].Properties })
        {
            Assert.Equal(values.Length + 1, properties!.Count);
            Assert.DoesNotContain("PendingRocket", properties.Keys);
            Assert.DoesNotContain("Position", properties.Keys);
        }
        battle.GetGameItem(ids[0]).SetValue(newKey, "changed");
        var restored = saved.RestoreBattle(Extensions());
        foreach (var id in ids)
        {
            var item = restored.GetGameItem(id);
            Assert.Equal(id, item.GetValue(newKey));
            for (var n = 0; n < values.Length; n++)
                Assert.Equal(values[n], item.GetValue($"extra{n}"));
        }
        Assert.Equal(JsonSerializer.Serialize(saved, GameState.Json), JsonSerializer.Serialize(Snapshot(restored), GameState.Json));
        var sibling = new Battle(parent, Config);
        Assert.Throws<KeyNotFoundException>(() => sibling.GetGameItem(ids[0]).GetValue(newKey));
        Assert.Null(Snapshot(sibling).Battle.Ships[0].Properties);
    }

    [Fact]
    public void PendingWritesAreInvisibleAndFailureRollsBackExistingAndNewProperties()
    {
        var battle = PreparedBattle();
        var item = battle.GetGameItem("Ship:10");
        var prior = battle.Transactions.ChangeLog.Entries.ToArray();
        var macro = new MacroCommand(item, buffer =>
        [
            new ActionCommand(() =>
            {
                buffer.SetValue("Shield", 1);
                buffer.SetValue("NewKey", new Marker(5));
            }),
            new ActionCommand(() =>
            {
                Assert.Equal(1, buffer.GetValue("Shield"));
                Assert.Equal(100, item.GetValue("Shield"));
                Assert.Throws<InvalidOperationException>(() => Snapshot(battle));
                throw new InvalidOperationException("second operation");
            })
        ], battle.Transactions);
        Assert.Equal("second operation", Assert.Throws<InvalidOperationException>(macro.Execute).Message);
        Assert.Equal(prior, battle.Transactions.ChangeLog.Entries);
        Assert.Throws<KeyNotFoundException>(() => item.GetValue("NewKey"));
        var saved = RoundTrip(battle);
        Assert.DoesNotContain("LocalService", JsonSerializer.Serialize(saved, GameState.Json));
        var restored = saved.RestoreBattle(Extensions());
        var target = restored.GetGameItem("Ship:10");
        Assert.Equal(100, target.GetValue("Shield"));
        Assert.Equal(new Marker(100), target.GetValue("Marker"));
        Assert.Equal(new Marker(100), restored.Transactions.ChangeLog.Entries.Single(e => e.PropertyKey == "Marker").NewValue);
        Assert.Throws<KeyNotFoundException>(() => target.GetValue("NewKey"));
        Assert.Throws<KeyNotFoundException>(() => target.GetValue("LocalService"));
        restored.Submit(new BattleOrder(1, 10, "Stamp"));
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Same(restored.Transactions, target.GetValue("LocalService"));
        Assert.NotSame(battle.Transactions, target.GetValue("LocalService"));
        Assert.Equal(new Marker(101), target.GetValue("Marker"));
    }

    [Fact]
    public void ValuesOutliveAutomaticAndExplicitLogPruningAndQueuedCommandsReadTheRestoredState()
    {
        var battle = new Battle(Extensions(), Config with { MaxTransactionLogEntries = 1 });
        battle.GetGameItem("Ship:10").SetValue("Shield", 1);
        battle.Submit(new BattleOrder(1, 10, "Stamp"));
        battle.Submit(BattleOrder.Move(1, 10));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal("Position", Assert.Single(battle.Transactions.ChangeLog.Entries).PropertyKey);
        Assert.Equal(1, battle.Transactions.PruneChangeLog(long.MaxValue));
        battle.Submit(new BattleOrder(1, 10, "Stamp"));
        battle.Submit(BattleOrder.Move(1, 10));
        var saved = RoundTrip(battle);
        Assert.Empty(saved.Battle.Transactions!.ChangeLog);
        var restored = saved.RestoreBattle(Extensions());
        Assert.Equal(new Marker(2), restored.GetGameItem("Ship:10").GetValue("Marker"));
        var graph = Snapshot(restored).Battle.CommandQueue!;
        Assert.Equal(saved.Battle.CommandQueue!.Queue, graph.Queue);
        Assert.Equal(saved.Battle.CommandQueue.Commands.Select(c => c.Id), graph.Commands.Select(c => c.Id));
        Assert.Equal("Stamp", restored.ProcessNextCommand()!.Value.Order.Kind.Value);
        Assert.Equal(new Marker(3), restored.GetGameItem("Ship:10").GetValue("Marker"));
        Assert.Equal(BattleOrder.Move(1, 10), restored.ProcessNextCommand()!.Value.Order);
    }

    [Fact]
    public void LegacyJsonOmitsPropertiesAndRejectsDuplicateKeysInNewJson()
    {
        var battle = new Battle(Config);
        var json = JsonSerializer.Serialize(Snapshot(battle), GameState.Json);
        Assert.DoesNotContain("\"properties\"", json);
        var old = JsonSerializer.Deserialize<GameState>(json, GameState.Json)!;
        var restored = old.RestoreBattle(new BattleScopeParent());
        Assert.Equal(battle.GetSnapshot().Ships, restored.GetSnapshot().Ships);
        var duplicate = json.Replace("\"fuel\":5", """
            "fuel":5,"properties":{"X":{"type":"int","data":1},"X":{"type":"int","data":2}}
            """);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<GameState>(duplicate, GameState.Json));
    }

    [Fact]
    public void ReservedDuplicateAndMalformedKeysCannotOverwriteTypedState()
    {
        var saved = RoundTrip(PreparedBattle());
        var properties = saved.Battle.Ships[0].Properties!;
        foreach (var key in new[] { "", " ", "Id", "velocity", "position", "Fuel", "PendingRocket", "PlayerId",
                     "IsActive", "IsTanker", "BaseDirection", "Properties", "sHiElD", "LocalService" })
        {
            properties.Add(key, SerializedValue.FromObject(1));
            Assert.Throws<InvalidDataException>(() => saved.RestoreBattle(Extensions()));
            properties.Remove(key);
        }
        Assert.Equal(5, saved.RestoreBattle(Extensions()).GetSnapshot().Ships[0].Fuel);
        var battle = new Battle(Config);
        battle.GetGameItem("Ship:10").SetValue("fuel", 10);
        Assert.Throws<InvalidDataException>(() => Snapshot(battle));
        foreach (var key in new[] { "Fuel", "OwnerPlayerId" })
            Assert.Throws<ArgumentException>(() => new BattleScopeParent("test", scope => scope.RegisterTransientProperty(key)));
    }

    [Fact]
    public void UnknownOrInvalidCodecsFailClosedInPropertiesAndLog()
    {
        var battle = PreparedBattle();
        var saved = RoundTrip(battle);
        Assert.Contains("marker", Assert.Throws<InvalidDataException>(() => saved.RestoreBattle(Extensions(null))).Message);
        Assert.Throws<InvalidDataException>(() => saved.RestoreBattle(Extensions("2")));
        var properties = saved.Battle.Ships[0].Properties!;
        var marker = properties["Marker"];
        properties.Remove("Marker");
        Assert.Contains("Marker", Assert.Throws<InvalidDataException>(() => saved.RestoreBattle(Extensions(null))).Message);
        foreach (var invalid in new SerializedValue?[]
        {
            null, marker with { Type = null! }, marker with { Type = "System.IO.FileInfo" },
            marker with { Data = JsonSerializer.SerializeToElement<object?>(null) },
            marker with { Data = JsonSerializer.SerializeToElement(new { version = "1", value = (string?)null }) },
            marker with { Data = JsonSerializer.SerializeToElement(new { version = "1", value = SerializedValue.FromObject("bad") }, GameState.Json) },
            new("int", JsonSerializer.SerializeToElement("bad"))
        })
        {
            properties["Marker"] = invalid!;
            Assert.Throws<InvalidDataException>(() => saved.RestoreBattle(Extensions()));
        }
        var other = new Battle(Extensions(null), Config);
        other.GetGameItem("Ship:10").SetValue("Unknown", new Marker(3));
        var error = Assert.Throws<InvalidDataException>(() => Snapshot(other));
        Assert.Contains("Unknown", error.Message);
        Assert.Contains("Marker", error.Message);
        var bad = Extensions(decode: _ => null!);
        properties["Marker"] = marker;
        Assert.Contains("Invalid result from codec", Assert.Throws<InvalidDataException>(() => saved.RestoreBattle(bad)).Message);
    }

    [Fact]
    public void RuntimeReferencesRequireExplicitExclusionAndNeverEnterTheSnapshot()
    {
        var parent = new BattleScopeParent("cache/1", scope => scope.RegisterTransientProperty("Cache"));
        var battle = new Battle(parent, Config);
        var ship = battle.GetGameItem("Ship:10");
        using var semaphore = new SemaphoreSlim(1);
        object[] dependencies = [new ActionCommand(() => { }), battle.Scope, Thread.CurrentThread, new object(), semaphore,
            (Action)(() => { }), battle.Scope.Resolve<IMovingObjectAdapterFactory>("IMovingObject.AdapterFactory"),
            battle.Scope.Resolve<IMovingObjectAdapterFactory>("IMovingObject.AdapterFactory").Create(ship)];
        foreach (var dependency in dependencies)
        {
            ship.SetValue("Cache", dependency);
            Assert.Null(RoundTrip(battle).Battle.Ships[0].Properties);
            var other = new Battle(Config);
            other.GetGameItem("Ship:10").SetValue("Cache", dependency);
            Assert.Contains("Cache", Assert.Throws<InvalidDataException>(() => Snapshot(other)).Message);
        }
    }

    [Fact]
    public void RuntimeTypesCannotUseCommandCodecsToBypassTheTransientPolicy()
    {
        var parent = new BattleScopeParent("runtime", scope =>
        {
            Register<object>(scope);
            Register<ActionCommand>(scope);
            Register<MovingObjectAdapter>(scope);
            Register<MovingObjectAdapterFactory>(scope);
        });
        var battle = new Battle(parent, Config);
        var item = battle.GetGameItem("Ship:10");
        var factory = battle.Scope.Resolve<IMovingObjectAdapterFactory>("IMovingObject.AdapterFactory");
        foreach (var value in new object[] { new object(), new ActionCommand(() => { }), factory, factory.Create(item) })
        {
            item.SetValue("Dependency", value);
            Assert.Contains("must be transient", Assert.Throws<InvalidDataException>(() => Snapshot(battle)).Message);
        }

        static void Register<T>(BattleScope scope) where T : notnull =>
            scope.RegisterParameter<T>(typeof(T).Name, _ => 1, _ => throw new InvalidOperationException());
    }

    [Fact]
    public async Task ParallelBattlesUseOnlyTheirOwnFrozenCodecs()
    {
        var first = Extensions();
        var second = Extensions(encode: x => x.Number.ToString(), decode: x => new(int.Parse((string)x)));
        Assert.Throws<InvalidOperationException>(() => first.Shared.RegisterTransientProperty("Marker"));
        Assert.Throws<InvalidOperationException>(() => new Battle(first, Config).Scope.RegisterTransientProperty("Marker"));
        await Parallel.ForEachAsync(Enumerable.Range(0, 40), (index, _) =>
        {
            var parent = index % 2 == 0 ? first : second;
            var battle = new Battle(parent, Config);
            battle.GetGameItem("Ship:10").SetValue("Marker", new Marker(index));
            var saved = RoundTrip(battle);
            var target = saved.RestoreBattle(parent);
            Assert.Equal(new Marker(index), target.GetGameItem("Ship:10").GetValue("Marker"));
            Assert.Throws<InvalidDataException>(() => saved.RestoreBattle(parent == first ? second : first));
            return ValueTask.CompletedTask;
        });
    }

    [Fact]
    public void AmbiguousParameterNamesNeedDistinctPortableIdsForUntypedProperties()
    {
        static BattleScopeParent Parent(string? alias) => new("same", scope =>
        {
            scope.RegisterParameter<Marker>("same", x => x.Number, value => new((int)value));
            scope.RegisterParameter<DateOnly>("same", x => x.DayNumber, value => DateOnly.FromDayNumber((int)value),
                propertyTypeId: alias);
        });
        var battle = new Battle(Parent(null), Config);
        battle.GetGameItem("Ship:10").SetValue("Day", new DateOnly(2026, 12, 21));
        Assert.Contains("ambiguous", Assert.Throws<InvalidDataException>(() => Snapshot(battle)).Message);
        var configured = new Battle(Parent("day"), Config);
        var item = configured.GetGameItem("Ship:10");
        item.SetValue("Day", new DateOnly(2026, 12, 21));
        item.SetValue("Other", new Marker(10));
        var restored = RoundTrip(configured).RestoreBattle(Parent("day")).GetGameItem("Ship:10");
        Assert.Equal(item.GetValue("Day"), restored.GetValue("Day"));
        Assert.Equal(item.GetValue("Other"), restored.GetValue("Other"));
    }
}
