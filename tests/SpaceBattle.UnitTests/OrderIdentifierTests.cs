using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class OrderIdentifierTests
{
    [Fact]
    public void BothOrderContractsCompareWithEnumsStringsAndOtherIdentifiers()
    {
        var move = BattleOrder.Move(1, 10);
        var standard = new AgentOrder(10, BattleOrderKind.Move);
        Assert.True(move.Kind == BattleOrderKind.Move);
        Assert.True(BattleOrderKind.Move == move.Kind);
        Assert.True(move.Kind != BattleOrderKind.Fire);
        Assert.True(move.Kind == "Move");
        Assert.True("Move" == move.Kind);
        Assert.True(standard.Kind == BattleOrderKind.Move);
        Assert.True("mOvE" == standard.Kind);
        Assert.Equal(move, BattleOrder.FromAgent(1, standard));
        Assert.Equal(BattleOrderKind.Move, new OrderIdentifier("move").StandardKind);

        var custom = new BattleOrder(1, 10, "DoubleMove");
        var agent = new AgentOrder(10, "doubleMove");
        Assert.True(agent.Kind != BattleOrderKind.Move);
        Assert.True("Move" != custom.Kind);
        Assert.True(custom.Kind.Equals(agent.Kind));
        Assert.True(custom.Kind.Equals((object)agent.Kind));
        Assert.False(custom.Kind.Equals((object)"DoubleMove"));
        Assert.False(custom.Kind.Equals((object?)null));
        Assert.Equal(custom.Kind.GetHashCode(), agent.Kind.GetHashCode());
        Assert.Contains(agent.Kind, new HashSet<OrderIdentifier> { custom.Kind });
        Assert.Equal(custom, BattleOrder.FromAgent(1, agent));
        Assert.Equal("doubleMove", agent.Kind.ToString());
        Assert.Null(custom.Kind.StandardKind);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData(" Move")]
    [InlineData("0")]
    [InlineData("Move, Fire")]
    [InlineData("Commands.Move")]
    public void MalformedOrdersCannotImpersonateStandardOrders(string? name)
    {
        var battle = new Battle(10, 10);
        var order = new BattleOrder(1, 10, name);
        Assert.False(battle.Accepts(order));
        Assert.Null(order.Kind.StandardKind);
        Assert.True(order.Kind != BattleOrderKind.Move);
        Assert.Throws<ArgumentException>(() => battle.Submit(order));
    }

    [Fact]
    public void DefaultIsSafeAndUndefinedEnumIsRejected()
    {
        var empty = default(OrderIdentifier);
        Assert.True(empty == (string?)null);
        Assert.True(BattleOrder.Move(1, 10).Kind != (string?)null);
        Assert.Equal(0, empty.GetHashCode());
        Assert.Equal("", empty.ToString());
        Assert.Equal(empty, JsonSerializer.Deserialize<OrderIdentifier>("null"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new AgentOrder(10, (BattleOrderKind)999));
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<OrderIdentifier>("0"));
    }

    [Theory]
    [InlineData("Move")]
    [InlineData("DoubleMove")]
    [InlineData("doubleMOVE")]
    public void AgentJsonPreservesIdentifierSpelling(string kind)
    {
        var json = $$"""{"shipId":10,"kind":"{{kind}}"}""";
        var agent = JsonSerializer.Deserialize<AgentOrder>(json, GameState.Json)!;
        Assert.Equal(kind, agent.Kind.Value);
        Assert.Equal(json, JsonSerializer.Serialize(agent, GameState.Json));
        var order = BattleOrder.FromAgent(1, agent);
        Assert.Equal(order, JsonSerializer.Deserialize<BattleOrder>(JsonSerializer.Serialize(order)));
    }

    [Theory]
    [InlineData("BattleOrder.Move(playerId, 10)", "order.Kind == BattleOrderKind.Move", "Move", 3)]
    [InlineData("new BattleOrder(playerId, 10, \"DoubleMove\")", "order.Kind == \"DoubleMove\"", "DoubleMove", 4)]
    public void RuntimeCompilesAndExecutesPlayerOrders(string create, string condition, string expected, int x)
    {
        var launch = new CSharpProgramRuntime().Launch(CSharpProgramRuntime.DefaultLanguage, $$"""
            using System.Collections.Generic;
            using SpaceBattle.Core;
            public sealed class Script : IPlayerProgram
            {
                public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
                {
                    var order = {{create}};
                    if ({{condition}})
                        return [order];
                    return [];
                }
            }
            """);
        Assert.True(launch.Succeeded, string.Join("\n", launch.Errors));
        using var session = launch.Session!;
        var battle = new Battle(OcpOrderTests.Extensions(), OcpOrderTests.Settings);
        var order = Assert.Single(session.DecideOrders(1, battle.GetSnapshot()));
        Assert.True(order.Kind == expected);
        battle.Submit(order);
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(x, 1), battle.GetSnapshot().Ships[0].Position);
    }
}
