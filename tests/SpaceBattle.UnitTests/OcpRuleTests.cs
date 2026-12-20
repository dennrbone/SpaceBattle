using System.Collections.Immutable;
using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class OcpRuleTests
{
    [Theory]
    [InlineData("Movement", "Commands.FireRocket", "Commands.Move")]
    [InlineData("StraightMove", "Commands.BurnFuel", "Commands.Move")]
    [InlineData("RotateClockwise", "Commands.ConsumeRocket", "Commands.RotateClockwise")]
    [InlineData("RotateCounterClockwise", "Commands.RotateClockwise", "Commands.RotateCounterClockwise")]
    [InlineData("Fire", "Commands.TransferFuel", "Commands.FireRocket")]
    [InlineData("Refuel", "Commands.FireRocket", "Commands.TransferFuel")]
    [InlineData("Collisions.Ship", "Commands.Move", "Collisions.Ship.Bounce")]
    [InlineData("DoubleMove", "Commands.FireRocket", "Commands.Move")]
    [InlineData("Fire", "Scopes.Current", "Commands.FireRocket")]
    [InlineData("Fire", "Commands.Macro", "Commands.FireRocket")]
    public void EveryRuleRequiresDeclaredCompatibility(string rule, string operation, string required)
    {
        var config = new BattleConfig
        {
            MovementFuelCost = 2,
            RuleConfigs = new Dictionary<string, string> { [rule] = JsonSerializer.Serialize(new[] { operation, required }) }
        };
        var error = Assert.Throws<FormatException>(() => new Battle(OcpOrderTests.Extensions(), config));
        Assert.StartsWith(rule, error.Message);
        Assert.Contains(operation, error.Message);
    }

    [Theory]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{")]
    [InlineData("""{"Fire":[],"Fire":[]}""")]
    [InlineData("""{"Unknown":[]}""")]
    [InlineData("""{"Fire":false}""")]
    [InlineData("""{"RotateClockwise":["Commands.BurnFuel","Commands.RotateClockwise"]}""")]
    [InlineData("""{"Refuel":["Commands.TransferFuel","Commands.TransferFuel"]}""")]
    [InlineData("""{"Move":["Commands.Move"]}""")]
    public void RejectsMalformedOrIncompleteSettings(string json) =>
        Assert.Throws<FormatException>(() => new Battle(new BattleConfig().WithRulesJson(json)));

    [Fact]
    public void ThreeBattlesShareFactoriesAndPreserveIndividualOperationOrder()
    {
        string[] rules =
        [
            """["Commands.Move"]""",
            """["Commands.CheckFuel","Commands.BurnFuel","Commands.Move"]""",
            """["Commands.Move","Commands.CheckFuel","Commands.BurnFuel"]"""
        ];
        var parent = new BattleScopeParent();
        var battles = rules.Select(json => new Battle(parent, new BattleConfig
        {
            MovementFuelCost = 1, RuleConfigs = new Dictionary<string, string> { ["Movement"] = json }
        })).ToArray();
        foreach (var battle in battles)
        {
            battle.AddShip(10, 1, new(9, 2), new(1, 0), 0);
            battle.Submit(BattleOrder.Move(1, 10));
        }
        Assert.Equal(rules, battles.Select(b => GameState.Create(1, 1, 2, b, 2).Battle.Config.RuleConfigs!["Movement"]));
        battles[0].Scope.Resolve<string[]>("Movement.config")[0] = "Commands.FireRocket";
        Assert.Equal("Commands.Move", Assert.Single(battles[0].Scope.Resolve<string[]>("Movement.config")));
        Assert.Equal([OrderResult.OutsideBattlefield, OrderResult.InsufficientFuel, OrderResult.OutsideBattlefield],
            battles.Select(b => b.ProcessNextCommand()!.Value.Result));
        var item = new GameItem();
        Assert.Throws<ArgumentException>(() => battles[0].Scope.Resolve<ICommand>("Movement", item, item));
        Assert.Throws<ArgumentException>(() => battles[0].Scope.Resolve<ICommand>("Commands.Move", 10));
        Assert.Throws<ArgumentException>(() => battles[1].Scope.Resolve<ICommand>("Refuel", item, item, 1));
        Assert.Throws<ArgumentException>(() => battles[2].Scope.Resolve<ICommand>("Collisions.Ship", item));
        Assert.NotSame(battles[0].Scope.Resolve<ICommand>("Commands.Move", item), battles[0].Scope.Resolve<ICommand>("Commands.Move", item));
    }

    [Fact]
    public void ValidatesDescriptionsAndDependenciesWithoutInvokingCommandFactories()
    {
        var calls = 0;
        var rule = new RuleDefinition("Custom", _ => """["Commands.Probe"]""");
        Battle Create(RuleDefinition definition, Type[] arguments, params string[] dependencies) =>
            new(new BattleScopeParent("test/1", scope =>
            {
                scope.RegisterRule(definition);
                scope.RegisterCommand("Commands.Probe", (_, _) =>
                {
                    calls++;
                    throw new InvalidOperationException();
                }, ["Custom"], dependencies, arguments);
            }), new BattleConfig());
        Assert.Contains("arguments", Assert.Throws<FormatException>(() => Create(rule, [typeof(int)])).Message);
        Assert.Contains("arguments", Assert.Throws<FormatException>(() => Create(rule, [typeof(IGameItem), typeof(int)])).Message);
        Assert.Throws<FormatException>(() => Create(rule with { Projections = ["Commands.Probe"] }, [typeof(int)]));
        Assert.Throws<FormatException>(() => Create(rule with { Dependencies = ["Absent"] }, [typeof(IGameItem)]));
        Assert.Contains("Absent", Assert.Throws<FormatException>(() => Create(rule, [typeof(IGameItem)], "Absent")).Message);
        Create(rule with { Dependencies = ["Battlefield"] }, [typeof(IGameItem)]);
        Assert.Equal(0, calls);
    }

    [Fact]
    public void RegistrationIsUnambiguousAndFrozenBeforeBattlesStart()
    {
        var rule = new RuleDefinition("Custom", _ => "[]");
        foreach (var key in new[] { "Movement", "Another.config", "Orders.Other", "Commands.Unknown" })
            Invalid(scope => scope.RegisterRule(rule with { Key = key }));
        Invalid(scope => scope.RegisterRule(rule with { Arguments = [typeof(string)] }));
        Invalid(scope => scope.RegisterRule(rule with { Arguments = [typeof(IGameItem), typeof(int), typeof(IGameItem)] }));
        Invalid(scope => scope.RegisterRule(rule with { AllowEmpty = true }));
        var shadow = new BattleScopeParent("conflict", scope => scope.RegisterRule(rule with { Key = "Battlefield" }));
        Assert.Throws<ArgumentException>(() => new Battle(shadow, new BattleConfig()));
        Invalid(scope => scope.RegisterRule(rule with { Required = ImmutableDictionary<string, int>.Empty.Add("Commands.Move", 0) }));
        Invalid(scope => scope.RegisterOrder(new("move", "Movement")));
        Invalid(scope => scope.RegisterOrder(new("Move.Macro", "Movement")));
        Invalid(scope => scope.RegisterOrder(new("New", "Missing")));
        Invalid(scope => scope.RegisterOrder(new("New", "Refuel")));
        foreach (var key in new[] { "Ioc.Register", "Commands.", "Commands.Move", "Commands.Unbound" })
            Invalid(scope => scope.RegisterCommand(key, (_, _) => throw new InvalidOperationException(),
                ["UnknownRule"], [], [typeof(IGameItem)]));
        BattleScope? retained = null;
        var battle = new Battle(new BattleScopeParent("v1", shared => retained = shared), new BattleConfig());
        Assert.Throws<InvalidOperationException>(() => battle.Scope.RegisterRule(rule));
        Assert.Throws<InvalidOperationException>(() => retained!.RegisterOrder(new("Late", "Movement")));
        Assert.Throws<InvalidOperationException>(() => retained!.Resolve<ICommand>("Ioc.Register", "Late",
            (BattleScope.Factory)((_, _) => 123)).Execute());
        Assert.Throws<FormatException>(() => new Battle(new BattleConfig
            { RuleConfigs = new Dictionary<string, string> { ["Fire"] = null! } }));
        foreach (var key in new[] { "Commands.Move", "Collisions.Ship.config" })
            Assert.Throws<ArgumentException>(() => new Battle(new BattleConfig
            {
                CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
                    { [key] = _ => throw new InvalidOperationException() }
            }));

        static void Invalid(Action<BattleScope> register) =>
            Assert.ThrowsAny<ArgumentException>(() => new BattleScopeParent("invalid", register));
    }

    [Fact]
    public void EmptyConfigurationRequiresAnExplicitFactoryAndIsDistinctFromJsonNull()
    {
        var parent = new BattleScopeParent("optional/1", scope => scope.RegisterRule(new("Optional", _ => "[]")
        {
            AllowEmpty = true,
            Build = (active, key, _) => new ActionCommand(() => Assert.Empty(active.Resolve<string[]>($"{key}.config")))
        }));
        var battle = new Battle(parent, new BattleConfig());
        battle.Scope.Resolve<ICommand>("Optional", new GameItem()).Execute();
        Assert.Throws<FormatException>(() => new Battle(parent, new BattleConfig().WithRulesJson("""{"Optional":null}""")));
    }

    [Fact]
    public void LegacyOperationMetadataStillRequiresDependencies()
    {
        var parent = new BattleScopeParent();
        parent.Update(new("Commands.Unmarked", "1", (_, _) => throw new InvalidOperationException()),
            new("HostService", "1", (_, _) => throw new InvalidOperationException()));
        foreach (var key in new[] { "Commands.Unmarked", "HostService" })
            Assert.Contains(key, Assert.Throws<FormatException>(() => new Battle(parent,
                new BattleConfig { MovementJson = JsonSerializer.Serialize(new[] { key, "Commands.Move" }) })).Message);
        parent.Update(new("Commands.Probe", "1", (_, _) => throw new InvalidOperationException()),
            new("RuleOperations.Movement.Commands.Probe", "1", (_, _) => true),
            new("CommandDependencies.Commands.Probe", "1", (_, _) => new[] { "Unavailable" }));
        var config = new BattleConfig { MovementJson = """["Commands.Probe","Commands.Move"]""" };
        Assert.Contains("Unavailable", Assert.Throws<FormatException>(() => new Battle(parent, config)).Message);
        parent.Update(new ScopeRegistration("Movement.config", "1", (_, _) => new[] { "Commands.FireRocket" }));
        Assert.Throws<ArgumentException>(() => new Battle(parent, config));
    }
}
