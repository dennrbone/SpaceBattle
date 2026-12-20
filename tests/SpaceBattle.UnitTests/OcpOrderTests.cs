using System.Collections.Immutable;
using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class OcpOrderTests
{
    public static BattleScopeParent Extensions() => new("double-move/1", scope =>
    {
        scope.RegisterRule(new("DoubleMove", _ => """["Commands.Move","Commands.Move"]""")
        {
            Required = ImmutableDictionary<string, int>.Empty.Add("Commands.Move", 2),
            Allowed = ["Commands.Move", "Commands.BurnFuel"]
        });
        scope.RegisterOrder(new("DoubleMove", "DoubleMove"));
    });

    public static BattleConfig Settings => new BattleConfig
    {
        Width = 6, MovementFuelCost = 1,
        InitialShips = [new(10, 1, new(2, 1), 0, 5), new(20, 2, new(1, 8), 0, 5)]
    }.WithRulesJson("""
        {
          "DoubleMove": ["Commands.Move", "Commands.BurnFuel", "Commands.Move"],
          "Movement": ["Commands.Move"]
        }
        """);

    [Fact]
    public void DoubleMovePreservesTheQueuedGraphAcrossJsonAndRollsBackOnTheSecondMove()
    {
        var battle = new Battle(Extensions(), Settings);
        var order = new BattleOrder(1, 10, "DoubleMove");
        battle.Submit(order);
        battle.Submit(order);
        battle.Submit(BattleOrder.Move(1, 10));
        var state = RoundTrip(battle);
        Assert.Equal("""["Commands.Move","Commands.BurnFuel","Commands.Move"]""", state.Battle.Config.RuleConfigs!["DoubleMove"]);
        var graph = state.Battle.CommandQueue!;
        var nodes = graph.Commands.ToDictionary(node => node.Id);
        Assert.Equal(13, nodes.Count);
        foreach (var id in graph.Queue.Take(2))
        {
            Assert.Equal("Orders.DoubleMove", nodes[id].FactoryKey);
            var macro = nodes[Assert.Single(nodes[id].Children!)];
            Assert.Equal("Commands.Macro", macro.FactoryKey);
            Assert.Equal(["Commands.Move", "Commands.BurnFuel", "Commands.Move"], macro.Children!.Select(key => nodes[key].FactoryKey));
        }
        Assert.Throws<InvalidDataException>(() => state.Validate());
        var otherParent = Extensions();
        var restored = state.RestoreBattle(otherParent);
        Assert.Equal(graph.Queue, RoundTrip(restored).Battle.CommandQueue!.Queue);
        Assert.Equal(new OrderOutcome(order, OrderResult.Executed), restored.ProcessNextCommand());
        Assert.Equal(new Vector2D(4, 1), restored.GetSnapshot().Ships[0].Position);
        var committed = restored.Transactions.ChangeLog.Entries.ToArray();
        Assert.Equal(new OrderOutcome(order, OrderResult.OutsideBattlefield), restored.ProcessNextCommand());
        Assert.Equal(new Vector2D(4, 1), restored.GetSnapshot().Ships[0].Position);
        Assert.Equal(4, restored.GetSnapshot().Ships[0].Fuel);
        Assert.Equal(committed, restored.Transactions.ChangeLog.Entries);
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(5, 1), restored.GetSnapshot().Ships[0].Position);
        Assert.Null(restored.ProcessNextCommand());

        var legacy = state with { Battle = state.Battle with { CommandQueue = null } };
        var fromOrders = legacy.RestoreBattle(otherParent);
        Assert.Equal(order, fromOrders.ProcessNextCommand()!.Value.Order);
        Assert.Equal(new Vector2D(4, 1), fromOrders.GetSnapshot().Ships[0].Position);
    }

    [Fact]
    public void RestoredOrderCannotChangeItsTargetOperationOrArguments()
    {
        var parent = Extensions();
        var battle = new Battle(parent, Settings);
        battle.Submit(new BattleOrder(1, 10, "DoubleMove"));
        var state = RoundTrip(battle);
        var commands = state.Battle.CommandQueue!.Commands;
        var index = Array.FindIndex(commands, entry => entry.FactoryKey == "Commands.Move");
        var move = commands[index];
        commands[index] = move with { FactoryKey = "Commands.FireRocket" };
        Assert.Contains("DoubleMove", Assert.Throws<InvalidDataException>(() => state.RestoreBattle(parent)).Message);
        commands[index] = move with { ObjectIds = ["Ship:20"] };
        Assert.Throws<InvalidDataException>(() => state.RestoreBattle(parent));
        commands[index] = move;
        var root = commands.Single(entry => entry.FactoryKey == "Orders.DoubleMove");
        var macro = commands.Single(entry => entry.FactoryKey == "Commands.Macro");
        foreach (var child in new[] { move, macro with { Children = null } })
        {
            var broken = new CommandQueueState([root.Id], [root with { Children = [child.Id] }, child]);
            Assert.Throws<InvalidDataException>(() =>
                (state with { Battle = state.Battle with { CommandQueue = broken } }).RestoreBattle(parent));
        }
        state.Battle.Orders[0] = state.Battle.Orders[0] with { Key = null! };
        Assert.Throws<InvalidDataException>(() => state.RestoreBattle(parent));
    }

    [Fact]
    public void RemovingRegistrationLeavesStandardOrdersAndTheirMultiplicityUnchanged()
    {
        var parent = Extensions();
        var vanilla = new Battle(6, 6);
        var order = new BattleOrder(1, 10, "DoubleMove");
        Assert.Throws<ArgumentException>(() => vanilla.Submit(order));
        Assert.Null(vanilla.ProcessNextCommand());
        Assert.Throws<FormatException>(() => new Battle(Settings));
        var battle = new Battle(parent, Settings with { RuleConfigs = null });
        battle.Submit(order);
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(5, battle.GetSnapshot().Ships[0].Fuel);
        battle.Submit(order with { PlayerId = 2 });
        battle.Submit(order with { ShipId = 77 });
        Assert.Equal(OrderResult.ShipNotOwnedByPlayer, battle.ProcessNextCommand()!.Value.Result);
        Assert.Equal(OrderResult.ShipNotFound, battle.ProcessNextCommand()!.Value.Result);
        Assert.Contains("exactly 2", Assert.Throws<FormatException>(() =>
            new Battle(parent, Settings.WithRulesJson("""{"DoubleMove":["Commands.Move"]}"""))).Message);
        Assert.Contains("exactly one", Assert.Throws<FormatException>(() =>
            new Battle(parent, Settings.WithRulesJson("""{"Movement":["Commands.Move","Commands.Move"]}"""))).Message);
    }

    [Fact]
    public void TypedOrderParametersAndCustomCommandSurviveRestoration()
    {
        var created = 0;
        var parent = new BattleScopeParent("fuel/1", scope =>
        {
            scope.RegisterCommand("Commands.AddFuel", (_, args) =>
            {
                created++;
                var target = (IGameItem)args[0];
                var amount = (int)args[1];
                return new ActionCommand(() => target.SetValue("Fuel", (int)target.GetValue("Fuel") + amount));
            }, ["FuelBonus"], [], [typeof(IGameItem), typeof(int)]);
            var rule = new RuleDefinition("FuelBonus", _ => """["Commands.AddFuel"]""")
            {
                Arguments = [typeof(IGameItem), typeof(int)],
                Validate = (_, keys) =>
                {
                    if (keys.Count > 1)
                        throw new FormatException("FuelBonus: only one Commands.AddFuel allowed.");
                }
            };
            scope.RegisterRule(rule);
            scope.RegisterOrder(new("Bonus", rule.Key)
            {
                Arguments = rule.Arguments,
                Accepts = order => order.Parameters is "1" or "2",
                Bind = context => [context.ItemOf(context.Ship), int.Parse(context.Order.Parameters!)],
                Validate = context =>
                {
                    if (context.Ship.Fuel > 5)
                        throw new OrderRejectedException(OrderResult.InvalidRefuelAmount, "Already received a bonus.");
                },
                Execute = (context, command) =>
                {
                    command.Execute();
                    context.Record(new BattleEvent(BattleEventKind.FuelTransferred, context.Order.PlayerId, context.Ship.Id));
                }
            });
        });
        var settings = Settings with { RuleConfigs = null };
        Assert.Throws<FormatException>(() => new Battle(parent,
            settings.WithRulesJson("""{"FuelBonus":["Commands.AddFuel","Commands.AddFuel"]}""")));
        var battle = new Battle(parent, settings);
        Assert.Equal(0, created);
        var order = BattleOrder.FromAgent(1, new AgentOrder(10, "Bonus", Parameters: JsonSerializer.SerializeToElement(2)));
        Assert.Throws<ArgumentException>(() => battle.Submit(order with { Parameters = "-1" }));
        battle.Submit(order);
        battle.Submit(order with { Parameters = "1" });
        Assert.Equal(2, created);
        var state = RoundTrip(battle);
        var restored = state.RestoreBattle(parent);
        Assert.Equal(4, created);
        Assert.Equal(order, restored.ProcessNextCommand()!.Value.Order);
        Assert.Equal(OrderResult.InvalidRefuelAmount, restored.ProcessNextCommand()!.Value.Result);
        Assert.Equal(7, restored.GetSnapshot().Ships[0].Fuel);
        Assert.Single(restored.Events, e => e.Kind == BattleEventKind.FuelTransferred);

        var nodes = state.Battle.CommandQueue!.Commands;
        var bonus = nodes.First(n => n.FactoryKey == "Commands.AddFuel");
        var index = Array.IndexOf(nodes, bonus);
        nodes[index] = bonus with { Parameters = null };
        Assert.Throws<InvalidDataException>(() => state.Validate(scopeParent: parent));
        nodes[index] = bonus;
        bonus.Parameters!["arg0"] = SerializedValue.FromObject("2");
        Assert.Throws<InvalidDataException>(() => state.Validate(scopeParent: parent));
        bonus.Parameters["arg0"] = SerializedValue.FromObject(2);
        nodes.First(n => n.FactoryKey == "Orders.Bonus").Parameters!["parameters"] = SerializedValue.FromObject(2);
        Assert.Throws<InvalidDataException>(() => state.Validate(scopeParent: parent));
    }

    [Fact]
    public void UploadedProgramsUseTheHostCatalogAndCannotSubmitUnknownOrSpoofedOrders()
    {
        var server = new SpaceBattleServer(scopeParent: Extensions());
        server.RegisterRuleSet(new("duel", "Duel", (_, _) => Settings with
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 3), new(20, 2, new(3, 1), 0, 3)]
        }));
        foreach (var name in new[] { "alice", "bob" })
        {
            var session = server.Login(server.RegisterPlayer(name, "pw").Login, "pw");
            var program = server.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, """
                using System.Collections.Generic;
                using SpaceBattle.Core;
                public sealed class Script : IPlayerProgram
                {
                    public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
                        => playerId == 1 ? [new(1, 10, "DoubleMove")] : [new(2, 20, "Unknown"), new(1, 10, "Move")];
                }
                """);
            Assert.Equal(ProgramStatus.Admitted, program.Status);
            server.SelectRules(session, ["duel"]);
            server.ActivateParticipation(session);
        }
        int id = server.RunMatchmaking().Battle!.BattleId;
        server.StartBattle(id);
        var result = server.RunBattleToCompletion(id, 1);
        Assert.Equal(BattleStatus.Draw, result.Outcome);
        Assert.Equal(1, result.Statistics.ExecutedOrders);
        Assert.Equal(2, result.Statistics.RejectedOrders);
    }

    private static GameState RoundTrip(Battle battle) => JsonSerializer.Deserialize<GameState>(
        JsonSerializer.SerializeToUtf8Bytes(GameState.Create(1, 1, 2, battle, 2), GameState.Json), GameState.Json)!;
}
