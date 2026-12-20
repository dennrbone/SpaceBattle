using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class ParameterCodecTests
{
    private readonly record struct FuelAmount(int Value);
    private readonly record struct Reserve(int Value);
    private readonly record struct Limit(int Value);

    internal static BattleScopeParent Extensions() => new("fuel-range/1", scope =>
    {
        // Collisions with a positional key, another codec and the first generated suffix.
        scope.RegisterParameter<FuelAmount>("arg3", x => x.Value, x => new((int)x));
        scope.RegisterParameter<Reserve>("arg3#2", x => x.Value, x => new((int)x));
        scope.RegisterParameter<Limit>("arg3", x => x.Value, x => new((int)x));
        var rule = new RuleDefinition("FuelRange", _ => """["Commands.FuelRange"]""")
        {
            Arguments = [typeof(IGameItem), typeof(FuelAmount), typeof(Reserve), typeof(FuelAmount),
                typeof(int), typeof(Limit), typeof(FuelAmount)]
        };
        scope.RegisterCommand("Commands.FuelRange", (_, args) =>
        {
            var target = (IGameItem)args[0];
            int[] digits = [((FuelAmount)args[1]).Value, ((Reserve)args[2]).Value, ((FuelAmount)args[3]).Value,
                (int)args[4], ((Limit)args[5]).Value, ((FuelAmount)args[6]).Value];
            return new ActionCommand(() => target.SetValue("Fuel", digits.Aggregate(0, (n, digit) => n * 10 + digit)));
        }, [rule.Key], [], [.. rule.Arguments]);
        scope.RegisterRule(rule);
        scope.RegisterOrder(new("FuelRange", rule.Key)
        {
            Arguments = rule.Arguments,
            Bind = context => [context.ItemOf(context.Ship), new FuelAmount(1), new Reserve(2),
                new FuelAmount(3), 4, new Limit(5), new FuelAmount(6)]
        });
    });

    internal static Battle QueuedBattle()
    {
        var battle = new Battle(Extensions(), OcpOrderTests.Settings with { RuleConfigs = null });
        battle.Submit(new BattleOrder(1, 10, "FuelRange"));
        return battle;
    }

    [Fact]
    public void RepeatedAndConflictingNamesSurviveReorderedJsonAndDetectSwappedValues()
    {
        var state = RoundTrip(QueuedBattle());
        var graph = state.Battle.CommandQueue!;
        var leaf = graph.Commands.Single(c => c.FactoryKey == "Commands.FuelRange");
        var parameters = leaf.Parameters!;
        Assert.Equal(6, parameters.Count);
        Assert.Equal(1, parameters["arg3"].ToObject());
        Assert.Equal(2, parameters["arg3#2"].ToObject());
        var sorted = parameters.Reverse().ToArray();
        parameters.Clear();
        foreach (var (name, value) in sorted)
            parameters.Add(name, value);
        var restored = state.RestoreBattle(Extensions());
        Assert.Equal(graph.Queue, RoundTrip(restored).Battle.CommandQueue!.Queue);
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(123456, restored.GetSnapshot().Ships[0].Fuel);

        var last = parameters.Single(p => p.Value.ToObject().Equals(6)).Key;
        (parameters[last], parameters["arg3"]) = (parameters["arg3"], parameters[last]);
        Assert.Throws<InvalidDataException>(() => state.RestoreBattle(Extensions()));
    }

    [Fact]
    public void DirectCommandUsesDeclaredTypesAndSkipsObjectsWhenNumberingParameters()
    {
        var received = new List<int>();
        var parent = new BattleScopeParent("numbers/1", scope =>
        {
            scope.RegisterParameter<IConvertible>("arg0", x => x.ToString(null)!, x => int.Parse((string)x));
            scope.RegisterCommand("Commands.Numbers", (_, args) => new ActionCommand(() =>
            {
                received.Add((int)args[1]);
                received.Add((int)args[3]);
                received.Add((int)args[4]);
            }), [], [], [typeof(IGameItem), typeof(int), typeof(IGameItem), typeof(IConvertible), typeof(IConvertible)]);
        });
        var battle = new Battle(parent, OcpOrderTests.Settings with { RuleConfigs = null });
        var first = battle.GetGameItem("Ship:10");
        var second = battle.GetGameItem("Ship:20");
        ICommand Resolve() => battle.Scope.Resolve<ICommand>("Commands.Numbers", first, 9, second, 2, 8);
        var command = Resolve();
        Assert.NotSame(command, Resolve());
        battle.Submit(command);
        var state = RoundTrip(battle);
        var values = Assert.Single(state.Battle.CommandQueue!.Commands).Parameters!;
        Assert.Equal(9, values["arg0"].ToObject());
        Assert.Equal("2", values["arg0#1"].ToObject());
        Assert.Equal("8", values["arg0#2"].ToObject());
        Assert.True(state.RestoreBattle(parent).ExecuteNextCommand());
        Assert.Equal([9, 2, 8], received);
        values.Remove("arg0#1");
        Assert.Throws<InvalidDataException>(() => state.RestoreBattle(parent));
    }

    [Fact]
    public void LegacyRefuelUsesTransferAmountInBothOrderAndOperation()
    {
        var battle = new Battle(new BattleConfig
        {
            RefuelEnabled = true, MaxFuelTransfer = 5,
            InitialShips = [new(10, 1, new(1, 1), 0, 2), new(11, 1, new(1, 2), 0, 8, IsTanker: true),
                new(20, 2, new(5, 5), 0, 3)]
        });
        battle.Submit(BattleOrder.Refuel(1, 10, 11, 3));
        var state = RoundTrip(battle);
        var commands = state.Battle.CommandQueue!.Commands;
        Assert.Equal(3, commands.Single(c => c.FactoryKey == "Orders.Refuel").Parameters!["transferAmount"].ToObject());
        var leaf = commands.Single(c => c.FactoryKey == "Commands.TransferFuel");
        Assert.Equal("transferAmount", Assert.Single(leaf.Parameters!).Key);
        leaf.Parameters!["transferAmount"] = JsonSerializer.Deserialize<SerializedValue>(
            """{"type":"int","data":3}""", GameState.Json)!;
        var restored = state.Restore(null);
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(5, restored.GetSnapshot().Ships[0].Fuel);
    }

    [Fact]
    public void LegacyPositionalArgumentsBeyondNineRestoreInNumericOrder()
    {
        var args = Enumerable.Range(0, 14).Cast<object>().ToArray();
        object[]? executed = null;
        void Configure(BattleScope scope) => scope.Register("Commands.Positions", (_, values) =>
            new ActionCommand(() => executed = values[1..]));
        var battle = new Battle(OcpOrderTests.Settings with { RuleConfigs = null }, Configure);
        battle.Submit(battle.Scope.Resolve<ICommand>("Commands.Positions", [battle.GetGameItem("Ship:10"), .. args]));
        var state = RoundTrip(battle);
        Assert.True(state.Restore(null, Configure).ExecuteNextCommand());
        Assert.Equal(args, executed);

        var leaf = Assert.Single(state.Battle.CommandQueue!.Commands);
        leaf.Parameters!.Clear();
        leaf.Parameters.Add("transferAmount", SerializedValue.FromObject(8));
        leaf.Parameters.Add("arg0", SerializedValue.FromObject(7));
        Assert.True(state.Restore(null, Configure).ExecuteNextCommand());
        Assert.Equal(new object[] { 7, 8 }, executed);
    }

    private static GameState RoundTrip(Battle battle) => JsonSerializer.Deserialize<GameState>(
        JsonSerializer.Serialize(GameState.Create(1, 1, 2, battle, 2), GameState.Json), GameState.Json)!;
}
