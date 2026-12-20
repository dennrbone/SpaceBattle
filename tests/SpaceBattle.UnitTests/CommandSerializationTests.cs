using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

public sealed class CommandSerializationTests
{
    private const string ManagementToken = "management-token-0123456789abcdef";
    private const string PeerToken = "peer-shared-token-0123456789abcdef";

    [Fact]
    public void SerializesAndRestoresMixedICommandAndMacroCommandQueueInFifoOrder()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            MovementFuelCost = 1,
            RocketAmmoCost = 1,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(0, 8), 0d)],
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 5, Rockets: 2),
                new(11, 1, new(1, 2), 0d, Fuel: 10, IsTanker: true),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });

        battle.Submit(BattleOrder.Fire(1, 10));
        Assert.True(battle.ProcessNextCommand()!.Value.Succeeded);
        battle.AdvanceStep(); // Spawns meteorite (id 2) and moves rocket (id 1)

        var ship10 = battle.GetGameItem("Ship:10");
        var ship11 = battle.GetGameItem("Ship:11");
        var rocket1 = battle.GetGameItem("Rocket:1");
        var meteorite2 = battle.GetGameItem("Meteorite:2");

        // Enqueue: direct Move on ship, two Refuel orders with DIFFERENT amounts,
        // a nested multi-object MacroCommand, direct single-item Commands.Macro, direct Moves on rocket & meteorite.
        var directMove = battle.Scope.Resolve<ICommand>("Commands.Move", ship10);
        battle.Submit(directMove);
        battle.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        battle.Submit(BattleOrder.Refuel(1, 10, 11, 4));

        var nestedMacro = battle.Scope.Resolve<ICommand>(
            "Commands.Macro",
            new IGameItem[] { ship10, ship11 },
            (Func<IReadOnlyList<IGameItem>, ICommand[]>)(items =>
            [
                battle.Scope.Resolve<ICommand>("Refuel", items[0], items[1], new FuelTransferRequest(1)),
                battle.Scope.Resolve<ICommand>("Movement", items[0])
            ]));
        battle.Submit(nestedMacro);

        var singleItemMacro = battle.Scope.Resolve<ICommand>(
            "Commands.Macro",
            ship10,
            (Func<IGameItem, ICommand[]>)(item =>
            [
                battle.Scope.Resolve<ICommand>("Commands.RotateClockwise", item)
            ]));
        battle.Submit(singleItemMacro);

        var directMacroCtor = new MacroCommand(
            [rocket1, meteorite2],
            items =>
            [
                battle.Scope.Resolve<ICommand>("Commands.Move", items[0]),
                battle.Scope.Resolve<ICommand>("Commands.Move", items[1])
            ],
            battle.Transactions);
        battle.Submit(directMacroCtor);

        var snapshot = GameState.Create(10, 1, 2, battle, 4);
        var json = JsonSerializer.Serialize(snapshot, GameState.Json);
        Assert.DoesNotContain("BattleScope", json, StringComparison.Ordinal);
        Assert.DoesNotContain("GameTransaction", json, StringComparison.Ordinal);

        var saved = JsonSerializer.Deserialize<GameState>(json, GameState.Json)!;
        var queueState = saved.Battle.CommandQueue!;
        Assert.Equal(6, queueState.Queue.Length);

        var byId = queueState.Commands.ToDictionary(node => node.Id);
        Assert.Equal("Commands.Move", byId[queueState.Queue[0]].FactoryKey);
        Assert.Equal(["Ship:10"], byId[queueState.Queue[0]].ObjectIds);
        Assert.Equal("Orders.Refuel", byId[queueState.Queue[1]].FactoryKey);
        Assert.Equal("Orders.Refuel", byId[queueState.Queue[2]].FactoryKey);
        Assert.Equal("Commands.Macro", byId[queueState.Queue[3]].FactoryKey);
        Assert.Equal(2, byId[queueState.Queue[3]].Children!.Length);

        // Restored battle preserves exact serialized JSON and executes identically in FIFO order.
        var restored = saved.Restore(null);
        Assert.Equal(JsonSerializer.Serialize(saved.Battle, GameState.Json), JsonSerializer.Serialize(restored.Capture(), GameState.Json));

        // ProcessNextCommand rejects direct non-order ICommand without consuming it.
        Assert.Throws<InvalidOperationException>(() => restored.ProcessNextCommand());

        // 1. Direct Commands.Move on Ship:10: (1,1) -> (2,1), fuel stays 5
        Assert.True(battle.ExecuteNextCommand());
        Assert.True(restored.ExecuteNextCommand());
        Assert.Equal(new Vector2D(2, 1), restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);

        // 2. First Refuel transfers 2 (NOT overwritten by second Refuel's 4!)
        Assert.Equal(OrderResult.Executed, battle.ProcessNextCommand()!.Value.Result);
        Assert.Equal(OrderResult.Executed, restored.ProcessNextCommand()!.Value.Result);
        Assert.Equal(7, restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(8, restored.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        // 3. Second Refuel transfers 4
        Assert.True(battle.ExecuteNextCommand());
        Assert.True(restored.ExecuteNextCommand());
        Assert.Equal(11, restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(4, restored.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        // 4. Nested multi-object MacroCommand (Refuel 1 + Movement burning 1): ship10 fuel=11, pos=(3,1), tanker fuel=3
        Assert.True(battle.ExecuteNextCommand());
        Assert.True(restored.ExecuteNextCommand());
        Assert.Equal(11, restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(new Vector2D(3, 1), restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(3, restored.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        // 5. Single-item MacroCommand (RotateClockwise)
        Assert.True(battle.ExecuteNextCommand());
        Assert.True(restored.ExecuteNextCommand());

        // 6. Multi-object MacroCommand moving Rocket:1 and Meteorite:2
        Assert.True(battle.ExecuteNextCommand());
        Assert.True(restored.ExecuteNextCommand());
        Assert.False(restored.ExecuteNextCommand());
        Assert.False(battle.ExecuteNextCommand());

        Assert.Equal(JsonSerializer.Serialize(battle.Capture(), GameState.Json), JsonSerializer.Serialize(restored.Capture(), GameState.Json));
    }

    [Fact]
    public void PreservesPendingCommandCompositionWhenRulesChangeAndKeepsHotUpdatesPerQuantum()
    {
        var parent = new BattleScopeParent();
        parent.Update(new ScopeRegistration("IMovingObject.Velocity", "v1", (_, _) => new Vector2D(1, 0)));

        var battle = new Battle(parent, new BattleConfig
        {
            Width = 10,
            Height = 10,
            MovementFuelCost = 2,
            MovementJson = """["Commands.CheckFuel", "Commands.Move", "Commands.BurnFuel"]""",
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 5),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });

        battle.Submit(BattleOrder.Move(1, 10));
        var saved = JsonSerializer.Deserialize<GameState>(
            JsonSerializer.Serialize(GameState.Create(1, 1, 2, battle, 2), GameState.Json), GameState.Json)!;

        // Change Movement rule in config to no-fuel Move ONLY before restoring.
        var updatedRules = new Dictionary<string, string>(saved.Battle.Config.RuleConfigs!, StringComparer.Ordinal)
        {
            ["Movement"] = """["Commands.Move"]"""
        };
        var withChangedRule = saved with
        {
            Battle = saved.Battle with
            {
                Config = saved.Battle.Config with
                {
                    MovementJson = """["Commands.Move"]""",
                    RuleConfigs = updatedRules
                }
            }
        };
        var restored = withChangedRule.Restore(null, scopeParent: parent);

        // Pending command retains its serialized [CheckFuel, Move, BurnFuel] composition (burns 2 fuel!).
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(2, 1), restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(3, restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);

        // New order submitted AFTER restore uses the changed rule (no fuel burned).
        restored.Submit(BattleOrder.Move(1, 10));
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(3, 1), restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(3, restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);

        // Hot dependency update takes effect only on the next RefreshRegistrations() (quantum boundary).
        parent.Update(new ScopeRegistration("IMovingObject.Velocity", "v2", (_, _) => new Vector2D(2, 0)));
        restored.Submit(BattleOrder.Move(1, 10));
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(4, 1), restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);

        restored.Scope.RefreshRegistrations();
        restored.Submit(BattleOrder.Move(1, 10));
        Assert.True(restored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(6, 1), restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);
    }

    [Fact]
    public void RestoresCustomParameterizedCommandsAndLegacySnapshotsWithoutCommandQueue()
    {
        var battle = new Battle(
            new BattleConfig
            {
                Width = 10,
                Height = 10,
                InitialShips =
                [
                    new(10, 1, new(1, 1), 0d, Fuel: 2),
                    new(20, 2, new(8, 8), Math.PI, Fuel: 2)
                ]
            },
            RegisterCustom);

        var ship10 = battle.GetGameItem("Ship:10");
        var boost = battle.Scope.Resolve<ICommand>("Commands.BoostFuel", ship10, 7, "nitro");
        var noParam = battle.Scope.Resolve<ICommand>("Commands.TouchShip", ship10);
        battle.Submit(boost);
        battle.Submit(noParam);

        var saved = JsonSerializer.Deserialize<GameState>(
            JsonSerializer.Serialize(GameState.Create(1, 1, 2, battle, 2), GameState.Json), GameState.Json)!;

        // Also test restoring fresh command instances via IoC factory without caching.
        var restored = saved.Restore(null, RegisterCustom);
        Assert.True(restored.ExecuteNextCommand());
        Assert.True(restored.ExecuteNextCommand());
        Assert.Equal(10, restored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);

        // Legacy snapshot (CommandQueue = null, Transactions = null, Scope = null) restores from Orders.
        var legacyBattle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 2),
                new(11, 1, new(1, 2), 0d, Fuel: 10, IsTanker: true),
                new(20, 2, new(8, 8), Math.PI, Fuel: 2)
            ]
        });
        legacyBattle.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        legacyBattle.Submit(BattleOrder.Refuel(1, 10, 11, 4));
        legacyBattle.Submit(BattleOrder.Move(1, 10));
        var legacyState = GameState.Create(2, 1, 2, legacyBattle, 2);
        legacyState = legacyState with
        {
            Battle = legacyState.Battle with { Scope = null, CommandQueue = null, Transactions = null }
        };
        var legacyRestored = JsonSerializer.Deserialize<GameState>(
            JsonSerializer.Serialize(legacyState, GameState.Json), GameState.Json)!.Restore(null);
        Assert.Equal(0, legacyRestored.Transactions.LastTransactionId);
        Assert.True(legacyRestored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(4, legacyRestored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.True(legacyRestored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(8, legacyRestored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.True(legacyRestored.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(2, 1), legacyRestored.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);

        // Order submitted before ship is added resolves lazily via ExecuteOrResolve.
        var delayedBattle = new Battle(new BattleConfig { Width = 6, Height = 6 });
        delayedBattle.Submit(BattleOrder.Move(1, 10));
        delayedBattle.AddShip(10, 1, new(1, 1), new(1, 0), 5);
        Assert.True(delayedBattle.ProcessNextCommand()!.Value.Succeeded);
        Assert.Equal(new Vector2D(2, 1), delayedBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Position);

        static void RegisterCustom(BattleScope scope)
        {
            scope.Register("Commands.BoostFuel", (_, args) => new ActionCommand(() =>
            {
                var item = (IGameItem)args[0];
                var amount = (int)args[1];
                var tag = (string)args[2];
                item.SetValue("Fuel", (int)item.GetValue("Fuel") + amount);
                item.SetValue("BoostTag", tag);
            }), version: "1");
            scope.Register("Commands.TouchShip", (_, args) => new ActionCommand(() =>
            {
                var item = (IGameItem)args[0];
                item.SetValue("Fuel", (int)item.GetValue("Fuel") + 1);
            }), version: "1");
        }
    }

    [Fact]
    public void RejectsCorruptedCommandGraphsUnknownCommandsCyclesLimitsAndInvalidValues()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 10,
            Height = 10,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 5),
                new(11, 1, new(1, 2), 0d, Fuel: 5, IsTanker: true),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });
        var baseState = GameState.Create(1, 1, 2, battle, 2);

        // Non-serializable commands and runtime graph errors on Submit / Capture
        Assert.Throws<ArgumentNullException>(() => battle.Submit((ICommand)null!));
        Assert.Throws<InvalidOperationException>(() => battle.Submit(new ActionCommand(() => { })));

        // Duplicate command instance enqueued twice fails Capture
        var dupBattle = new Battle(baseState.Battle.Config);
        var singleMove = dupBattle.Scope.Resolve<ICommand>("Commands.Move", dupBattle.GetGameItem("Ship:10"));
        dupBattle.Submit(singleMove);
        dupBattle.Submit(singleMove);
        Assert.Throws<InvalidOperationException>(() => GameState.Create(1, 1, 2, dupBattle, 2));

        // Command targeting foreign GameItem not belonging to battle fails Capture
        var foreignBattle = new Battle(baseState.Battle.Config);
        foreignBattle.Submit(foreignBattle.Scope.Resolve<ICommand>("Commands.Move", new GameItem("Ship:999")));
        Assert.Throws<InvalidOperationException>(() => GameState.Create(1, 1, 2, foreignBattle, 2));

        // Nesting depth > MaxNestingDepth fails Capture
        var deepBattle = new Battle(baseState.Battle.Config);
        var deepShip = deepBattle.GetGameItem("Ship:10");
        ICommand deep = deepBattle.Scope.Resolve<ICommand>("Commands.Move", deepShip);
        for (var i = 0; i <= CommandGraphSerializer.MaxNestingDepth; i++)
        {
            var inner = deep;
            deep = deepBattle.Scope.Resolve<ICommand>("Commands.Macro", deepShip, (Func<IGameItem, ICommand[]>)(_ => [inner]));
        }
        deepBattle.Submit(deep);
        Assert.Throws<InvalidOperationException>(() => GameState.Create(1, 1, 2, deepBattle, 2));

        // Graph size > MaxGraphSize fails Capture
        var hugeBattle = new Battle(baseState.Battle.Config);
        var hugeShip = hugeBattle.GetGameItem("Ship:10");
        for (var i = 0; i <= CommandGraphSerializer.MaxGraphSize; i++)
            hugeBattle.Submit(hugeBattle.Scope.Resolve<ICommand>("Commands.Move", hugeShip));
        Assert.Throws<InvalidOperationException>(() => GameState.Create(1, 1, 2, hugeBattle, 2));

        // SerializedValue round-trips & validation
        Assert.Equal(42L, SerializedValue.FromObject(42L).ToObject());
        Assert.Equal(true, SerializedValue.FromObject(true).ToObject());
        Assert.Equal(1.5d, SerializedValue.FromObject(1.5d).ToObject());
        Assert.Equal("abc", SerializedValue.FromObject("abc").ToObject());
        Assert.Equal(new Vector2D(2, 3), SerializedValue.FromObject(new Vector2D(2, 3)).ToObject());
        Assert.Equal(new PendingRocket(1, new(1, 2), 0.5d), SerializedValue.FromObject(new PendingRocket(1, new(1, 2), 0.5d)).ToObject());
        Assert.Equal(3, SerializedValue.FromObject(new FuelTransferRequest(3)).ToObject());
        Assert.Throws<ArgumentNullException>(() => SerializedValue.FromObject(null!));
        Assert.Throws<InvalidOperationException>(() => SerializedValue.FromObject(double.NaN));
        Assert.Throws<InvalidOperationException>(() => SerializedValue.FromObject(new PendingRocket(1, new(1, 1), double.PositiveInfinity)));
        Assert.Throws<InvalidOperationException>(() => SerializedValue.FromObject(battle.Scope));
        Assert.Throws<InvalidDataException>(() => new SerializedValue("", JsonSerializer.SerializeToElement(1)).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("unknown", JsonSerializer.SerializeToElement(1)).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("int", JsonSerializer.SerializeToElement(1.5)).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("long", JsonSerializer.SerializeToElement("bad")).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("double", JsonSerializer.SerializeToElement("bad")).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("bool", JsonSerializer.SerializeToElement(1)).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("string", JsonSerializer.SerializeToElement(1)).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("Vector2D", JsonSerializer.SerializeToElement(1)).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("PendingRocket", JsonSerializer.SerializeToElement(1)).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("PendingRocket", JsonSerializer.SerializeToElement(new { bad = 1 })).ToObject());
        Assert.Throws<InvalidDataException>(() => new SerializedValue("double", JsonDocument.Parse("1e999").RootElement).ToObject());

        // Corrupted CommandQueueState graphs on Restore
        var id1 = Guid.NewGuid();
        var id2 = Guid.NewGuid();
        var id3 = Guid.NewGuid();
        var validMove = new SerializedCommand(id1, "Commands.Move", ["Ship:10"]);

        Reject(new CommandQueueState(null!, []));
        Reject(new CommandQueueState([], null!));
        Reject(new CommandQueueState(Enumerable.Repeat(id1, CommandGraphSerializer.MaxGraphSize + 1).ToArray(), [validMove]));
        Reject(new CommandQueueState([id1], Enumerable.Repeat(validMove, CommandGraphSerializer.MaxGraphSize + 1).ToArray()));
        Reject(new CommandQueueState([id1], [null!]));
        Reject(new CommandQueueState([Guid.Empty], [new SerializedCommand(Guid.Empty, "Commands.Move", ["Ship:10"])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, " ", ["Ship:10"])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", null!)]));
        Reject(new CommandQueueState([id1], [validMove, validMove])); // duplicate UUID
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Ship:999"])])); // missing ship
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Rocket:999"])])); // missing rocket
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Meteorite:999"])])); // missing meteorite
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Ship:010"])])); // non-canonical id
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", [""])])); // empty object id
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Ship:10"], new() { [" "] = SerializedValue.FromObject(1) })]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Ship:10"], new() { ["p"] = null! })]));
        Reject(new CommandQueueState([Guid.Empty], [validMove])); // empty queue reference
        Reject(new CommandQueueState([id2], [validMove])); // missing queue reference
        Reject(new CommandQueueState([id1, id1], [validMove])); // duplicate reference in queue
        Reject(new CommandQueueState([], [validMove])); // unreferenced orphan

        // Cyclic macros: self-cycle and mutual cycle A -> B -> A
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Macro", ["Ship:10"], Children: [id1])]));
        Reject(new CommandQueueState([id1],
        [
            new SerializedCommand(id1, "Commands.Macro", ["Ship:10"], Children: [id2]),
            new SerializedCommand(id2, "Commands.Macro", ["Ship:10"], Children: [id1])
        ]));

        // DAG diamond / shared child UUID
        Reject(new CommandQueueState([id1],
        [
            new SerializedCommand(id1, "Commands.Macro", ["Ship:10"], Children: [id2, id2]),
            new SerializedCommand(id2, "Commands.Move", ["Ship:10"])
        ]));

        // Excessive nesting depth
        var deepIds = Enumerable.Range(0, CommandGraphSerializer.MaxNestingDepth + 2).Select(_ => Guid.NewGuid()).ToArray();
        var deepNodes = new List<SerializedCommand>();
        for (var i = 0; i < deepIds.Length - 1; i++)
            deepNodes.Add(new SerializedCommand(deepIds[i], "Commands.Macro", ["Ship:10"], Children: [deepIds[i + 1]]));
        deepNodes.Add(new SerializedCommand(deepIds[^1], "Commands.Move", ["Ship:10"]));
        Reject(new CommandQueueState([deepIds[0]], deepNodes.ToArray()));

        // Macro validation failures
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Macro", ["Ship:10"])])); // no children
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Macro", ["Ship:10"], Children: [])])); // empty children
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Macro", [], Children: [id2]), new SerializedCommand(id2, "Commands.Move", ["Ship:10"])])); // empty targets
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Macro", ["Ship:10"], new() { ["x"] = SerializedValue.FromObject(1) }, [id2]), new SerializedCommand(id2, "Commands.Move", ["Ship:10"])])); // unexpected params

        // Unknown / invalid leaf commands & parameters
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Unknown", ["Ship:10"])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "NotCommands.Move", ["Ship:10"])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Ship:10"], Children: [id2]), new SerializedCommand(id2, "Commands.Move", ["Ship:10"])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Ship:10", "Ship:11"])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.Move", ["Ship:10"], new() { ["extra"] = SerializedValue.FromObject(1) })]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.TransferFuel", ["Ship:10"], new() { ["transferAmount"] = SerializedValue.FromObject(2) })]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.TransferFuel", ["Ship:10", "Ship:11"])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.TransferFuel", ["Ship:10", "Ship:11"], new() { ["transferAmount"] = SerializedValue.FromObject("bad") })]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.TransferFuel", ["Ship:10", "Ship:11"], new() { ["transferAmount"] = SerializedValue.FromObject(2), ["extra"] = SerializedValue.FromObject(1) })]));

        // Order command validation failures
        var orderParams = new Dictionary<string, SerializedValue>
        {
            ["playerId"] = SerializedValue.FromObject(1),
            ["shipId"] = SerializedValue.FromObject(10)
        };
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Orders.Unknown", [], orderParams)]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Orders.Move", [])]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Orders.Move", [], new() { ["playerId"] = SerializedValue.FromObject("1"), ["shipId"] = SerializedValue.FromObject(10) })]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Orders.Move", [], new() { ["playerId"] = SerializedValue.FromObject(1), ["shipId"] = SerializedValue.FromObject(10), ["extra"] = SerializedValue.FromObject(0) })]));
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Orders.Move", ["Ship:10"], orderParams)])); // unbound order with objectIds
        Reject(new CommandQueueState([id1],
        [
            new SerializedCommand(id1, "Orders.Move", ["Ship:11"], orderParams, [id2]),
            new SerializedCommand(id2, "Commands.Move", ["Ship:10"])
        ])); // mismatched objectIds
        Reject(new CommandQueueState([id1],
        [
            new SerializedCommand(id1, "Orders.Move", ["Ship:10"], orderParams, [id2, id3]),
            new SerializedCommand(id2, "Commands.Move", ["Ship:10"]),
            new SerializedCommand(id3, "Commands.Move", ["Ship:10"])
        ])); // >1 child
        Reject(new CommandQueueState([id1],
        [
            new SerializedCommand(id1, "Commands.Macro", ["Ship:10"], Children: [id2]),
            new SerializedCommand(id2, "Orders.Move", [], orderParams)
        ])); // order nested in macro
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Orders.Refuel", [], orderParams)])); // missing tankerShipId/transferAmount
        Reject(new CommandQueueState([id1], [new SerializedCommand(id1, "Orders.Refuel", [], new()
        {
            ["playerId"] = SerializedValue.FromObject(1),
            ["shipId"] = SerializedValue.FromObject(10),
            ["tankerShipId"] = SerializedValue.FromObject("bad"),
            ["transferAmount"] = SerializedValue.FromObject(2)
        })]));

        // Custom command with 0 objects
        var customBattle = new Battle(baseState.Battle.Config, s => s.Register("Commands.CustomOp", (_, _) => new ActionCommand(() => { }), version: "1"));
        var customState = GameState.Create(1, 1, 2, customBattle, 2);
        Assert.Throws<InvalidDataException>(() => (customState with
        {
            Battle = customState.Battle with
            {
                CommandQueue = new CommandQueueState([id1], [new SerializedCommand(id1, "Commands.CustomOp", [])])
            }
        }).Restore(null, s => s.Register("Commands.CustomOp", (_, _) => new ActionCommand(() => { }), version: "1")));

        void Reject(CommandQueueState badQueue)
        {
            var broken = baseState with { Battle = baseState.Battle with { CommandQueue = badQueue } };
            Assert.Throws<InvalidDataException>(() => broken.Validate());
        }
    }

    [Fact]
    public async Task RejectsMigrationWhenLocalCollisionStrategyVersionsDifferAndSucceedsWhenMatching()
    {
        const string strategyKey = "Collisions.Ship.Custom";

        // Unit-level validation of CollisionStrategyRegistration guards
        Assert.Throws<ArgumentNullException>(() => new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = strategyKey,
            VersionedCollisionStrategies = new Dictionary<string, CollisionStrategyRegistration> { [strategyKey] = null! }
        }));
        Assert.Throws<ArgumentException>(() => new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = strategyKey,
            VersionedCollisionStrategies = new Dictionary<string, CollisionStrategyRegistration>
            {
                [strategyKey] = new(" ", _ => new ActionCommand(() => { }))
            }
        }));
        Assert.Throws<ArgumentNullException>(() => new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = strategyKey,
            VersionedCollisionStrategies = new Dictionary<string, CollisionStrategyRegistration>
            {
                [strategyKey] = new("1.0", null!)
            }
        }));

        var v1 = new Dictionary<string, CollisionStrategyRegistration>
        {
            [strategyKey] = new("1.0", _ => new ActionCommand(() => { }))
        };
        var v2 = new Dictionary<string, CollisionStrategyRegistration>
        {
            [strategyKey] = new("2.0", _ => new ActionCommand(() => { }))
        };

        var directBattle = new Battle(new BattleConfig
        {
            ShipCollisionRuleKey = strategyKey,
            VersionedCollisionStrategies = v1
        });
        var directSnapshot = GameState.Create(5, 1, 2, directBattle, 2);
        directSnapshot.Validate(v1);
        Assert.Throws<InvalidDataException>(() => directSnapshot.Validate(v2));

        using var scheduler = new BattleScheduler(1, new NullSnapshotSink());
        var restoredProxy = scheduler.RestoreBattle(directSnapshot, v1);
        scheduler.Relinquish(5, restoredProxy);

        // Two-server migration test: Server 1 (v1.0) -> Server 2 (v2.0) MUST be rejected before ownership handoff;
        // Server 1 (v1.0) -> Server 3 (v1.0) MUST succeed and preserve transaction counter & change log!
        var root = Path.Combine(Path.GetTempPath(), $"spacebattle-versioned-{Guid.NewGuid():N}");
        Directory.CreateDirectory(root);
        var port1 = FreePort();
        var port2 = FreePort();
        var port3 = FreePort();
        try
        {
            await using var server1 = await StartServerAsync(1, port1, Path.Combine(root, "node1"), v1,
                (2, port2), (3, port3));
            await using var server2 = await StartServerAsync(2, port2, Path.Combine(root, "node2"), v2,
                (1, port1));
            await using var server3 = await StartServerAsync(3, port3, Path.Combine(root, "node3"), v1,
                (1, port1));

            using var admin = new HttpClient();
            admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", ManagementToken);

            var battleId = (1 << 20) + 77;
            var config = new BattleConfig
            {
                Width = 10,
                Height = 10,
                RefuelEnabled = true,
                MaxFuelTransfer = 5,
                ShipCollisionRuleKey = strategyKey,
                InitialShips =
                [
                    new(10, 1, new(1, 1), 0d, Fuel: 2),
                    new(11, 1, new(1, 2), 0d, Fuel: 10, IsTanker: true),
                    new(20, 2, new(8, 8), Math.PI, Fuel: 5)
                ]
            };

            var createResp = await admin.PostAsJsonAsync(
                $"http://127.0.0.1:{port1}/control/battles/{battleId}",
                new { Player1Id = 1, Player2Id = 2, Config = config },
                GameState.Json);
            createResp.EnsureSuccessStatusCode();

            // Execute two refuel commands with different amounts on Server 1 to advance transaction counter and log.
            var scheduler1 = server1.Services.GetRequiredService<BattleScheduler>();
            Assert.True(SpinWait.SpinUntil(() => scheduler1.Receiver.GetOpenRequest(battleId, 1) is not null, TimeSpan.FromSeconds(5)));
            await SendUntilAcceptedAsync(scheduler1.Receiver, battleId, 1, 0, Guid.NewGuid(),
                [BattleOrder.Refuel(1, 10, 11, 2), BattleOrder.Refuel(1, 10, 11, 3)]);
            await SendUntilAcceptedAsync(scheduler1.Receiver, battleId, 2, 0, Guid.NewGuid(),
                [BattleOrder.Move(2, 20)]);
            Assert.True(SpinWait.SpinUntil(() => scheduler1.Receiver.GetOpenRequest(battleId, 1)?.Snapshot.Step >= 1, TimeSpan.FromSeconds(5)));

            // Transfer to incompatible Server 2 (v2.0) is rejected before ownership handoff!
            var failedMove = await admin.PostAsJsonAsync(
                $"http://127.0.0.1:{port1}/control/battles/{battleId}/transfer",
                new { Target = 2, TransferId = Guid.NewGuid() },
                GameState.Json);
            failedMove.EnsureSuccessStatusCode();
            var failedBody = await failedMove.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Aborted", failedBody.GetProperty("phase").GetString());

            // Server 1 STILL owns the battle! Checkpoint succeeds on Server 1.
            var cp1 = await admin.PostAsync($"http://127.0.0.1:{port1}/control/battles/{battleId}/save", null);
            cp1.EnsureSuccessStatusCode();
            var stateBeforeMove = (await cp1.Content.ReadFromJsonAsync<GameState>(GameState.Json))!;
            Assert.Equal(7, stateBeforeMove.Battle.Ships.Single(s => s.Id == 10).Fuel);
            Assert.Equal(5, stateBeforeMove.Battle.Ships.Single(s => s.Id == 11).Fuel);
            var txIdBeforeMove = stateBeforeMove.Battle.Transactions!.LastTransactionId;
            Assert.True(txIdBeforeMove >= 3);
            Assert.NotEmpty(stateBeforeMove.Battle.Transactions.ChangeLog);

            // Transfer to compatible Server 3 (v1.0) SUCCEEDS and preserves transaction counter & change log!
            var okMove = await admin.PostAsJsonAsync(
                $"http://127.0.0.1:{port1}/control/battles/{battleId}/transfer",
                new { Target = 3, TransferId = Guid.NewGuid() },
                GameState.Json);
            okMove.EnsureSuccessStatusCode();
            var okBody = await okMove.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal("Committed", okBody.GetProperty("phase").GetString());

            // Execute another order on Server 3 and verify transaction IDs continue monotonically without reuse.
            var scheduler3 = server3.Services.GetRequiredService<BattleScheduler>();
            Assert.True(SpinWait.SpinUntil(() => scheduler3.Receiver.GetOpenRequest(battleId, 1) is not null, TimeSpan.FromSeconds(5)));
            var stepOn3 = scheduler3.Receiver.GetOpenRequest(battleId, 1)!.Snapshot.Step;
            var msg1 = Guid.NewGuid();
            var msg2 = Guid.NewGuid();
            await SendUntilAcceptedAsync(scheduler3.Receiver, battleId, 1, stepOn3, msg1, [BattleOrder.Move(1, 10)]);
            await SendUntilAcceptedAsync(scheduler3.Receiver, battleId, 2, stepOn3, msg2, [BattleOrder.Move(2, 20)]);
            // Duplicate message returns Accepted without re-execution!
            await SendUntilAcceptedAsync(scheduler3.Receiver, battleId, 1, stepOn3, msg1, [BattleOrder.Move(1, 10)]);
            Assert.True(SpinWait.SpinUntil(() => scheduler3.Receiver.GetOpenRequest(battleId, 1)?.Snapshot.Step > stepOn3, TimeSpan.FromSeconds(5)));

            var cp3 = await admin.PostAsync($"http://127.0.0.1:{port3}/control/battles/{battleId}/save", null);
            cp3.EnsureSuccessStatusCode();
            var stateAfterMove = (await cp3.Content.ReadFromJsonAsync<GameState>(GameState.Json))!;
            Assert.True(stateAfterMove.Battle.Transactions!.LastTransactionId > txIdBeforeMove);
            Assert.Equal(new Vector2D(2, 1), stateAfterMove.Battle.Ships.Single(s => s.Id == 10).Position);

            // Restart Server 3 from disk and verify counter & log survive restart with zero re-execution!
            await server3.StopAsync();
            await server3.DisposeAsync();
            await using var server3Restarted = await StartServerAsync(3, port3, Path.Combine(root, "node3"), v1, (1, port1));
            var cp3AfterRestart = await admin.PostAsync($"http://127.0.0.1:{port3}/control/battles/{battleId}/save", null);
            cp3AfterRestart.EnsureSuccessStatusCode();
            var restartedState = (await cp3AfterRestart.Content.ReadFromJsonAsync<GameState>(GameState.Json))!;
            Assert.Equal(stateAfterMove.Battle.Transactions.LastTransactionId, restartedState.Battle.Transactions!.LastTransactionId);
            Assert.Equal(stateAfterMove.Battle.Transactions.ChangeLog.Length, restartedState.Battle.Transactions.ChangeLog.Length);
            Assert.Equal(new Vector2D(2, 1), restartedState.Battle.Ships.Single(s => s.Id == 10).Position);

            var restartedScheduler3 = server3Restarted.Services.GetRequiredService<BattleScheduler>();
            await SendUntilAcceptedAsync(restartedScheduler3.Receiver, battleId, 1, stepOn3, msg1, [BattleOrder.Move(1, 10)]);
            Assert.Equal(new Vector2D(2, 1), restartedState.Battle.Ships.Single(s => s.Id == 10).Position);
        }
        finally
        {
            if (Directory.Exists(root))
                Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task MovesBattleBetweenWorkersAndIsolatesConcurrentBattlesWithQueuesAndTransactions()
    {
        var sink = new StepWaiterSink();
        var parent = new BattleScopeParent();
        using var scheduler = new BattleScheduler(2, sink, scopeParent: parent);

        var battle1 = new Battle(parent, new BattleConfig
        {
            Width = 10,
            Height = 10,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 1),
                new(11, 1, new(1, 2), 0d, Fuel: 10, IsTanker: true),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });
        var battle2 = new Battle(parent, new BattleConfig
        {
            Width = 10,
            Height = 10,
            RefuelEnabled = true,
            MaxFuelTransfer = 5,
            InitialShips =
            [
                new(10, 1, new(1, 1), 0d, Fuel: 3),
                new(11, 1, new(1, 2), 0d, Fuel: 10, IsTanker: true),
                new(20, 2, new(8, 8), Math.PI, Fuel: 5)
            ]
        });

        var proxy1 = scheduler.StartBattle(1, 1, 2, battle1, workerIndex: 0);
        var proxy2 = scheduler.StartBattle(2, 1, 2, battle2, workerIndex: 1);

        await sink.WaitForStepAsync(1, 0);
        await sink.WaitForStepAsync(2, 0);

        // Move battle 1 from worker 0 to worker 1 while running concurrently with battle 2.
        Assert.True(await proxy1.MoveToAsync(1));

        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 1, 0, Guid.NewGuid(),
            [BattleOrder.Refuel(1, 10, 11, 2), BattleOrder.Refuel(1, 10, 11, 3)]));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(1, 2, 0, Guid.NewGuid(), [BattleOrder.Move(2, 20)]));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 1, 0, Guid.NewGuid(),
            [BattleOrder.Refuel(1, 10, 11, 1), BattleOrder.Move(1, 10)]));
        Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(2, 2, 0, Guid.NewGuid(), [BattleOrder.RotateClockwise(2, 20)]));

        var final1 = await proxy1.StopAsync();
        var final2 = await proxy2.StopAsync();

        Assert.Equal(6, final1.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(5, final1.Ships.Single(s => s.ShipId == 11).Fuel);
        Assert.Equal(4, final2.Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(9, final2.Ships.Single(s => s.ShipId == 11).Fuel);
        Assert.Equal(new Vector2D(2, 1), final2.Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(5, battle1.Transactions.ChangeLog.Entries.Count);
        Assert.Equal(5, battle2.Transactions.ChangeLog.Entries.Count);
        Assert.Contains(battle1.Transactions.ChangeLog.Entries, e => e.ObjectId == "Ship:10" && e.PropertyKey == "Fuel" && Equals(e.NewValue, 6));
        Assert.DoesNotContain(battle2.Transactions.ChangeLog.Entries, e => e.ObjectId == "Ship:10" && e.PropertyKey == "Fuel" && Equals(e.NewValue, 6));
    }

    private static async Task<WebApplication> StartServerAsync(
        int nodeId,
        int port,
        string directory,
        IReadOnlyDictionary<string, CollisionStrategyRegistration> strategies,
        params (int Id, int Port)[] peers)
    {
        var args = new List<string>
        {
            $"--BattleServer:Port={port}",
            "--BattleServer:Workers=2",
            "--BattleServer:Demo=false",
            $"--BattleServer:NodeId={nodeId}",
            $"--BattleServer:DataDirectory={directory}",
            $"--BattleServer:ManagementToken={ManagementToken}",
            "--BattleServer:AlicePassword=alice-pass",
            "--BattleServer:BobPassword=bob-pass"
        };
        foreach (var (peerId, peerPort) in peers)
        {
            args.Add($"--BattleServer:Peers:{peerId}:Address=http://127.0.0.1:{peerPort}");
            args.Add($"--BattleServer:Peers:{peerId}:Token={PeerToken}");
        }

        var app = Program.Build(args.ToArray(), strategies);
        await app.StartAsync();
        return app;
    }

    private static async Task SendUntilAcceptedAsync(
        Receiver receiver, int battleId, int playerId, int replyToStep, Guid messageId, IReadOnlyList<BattleOrder> orders)
    {
        for (var attempt = 0; attempt < 100; attempt++)
        {
            var (receipt, _) = await receiver.ReceiveAsync(battleId, playerId, replyToStep, messageId, orders);
            if (receipt == ReplyReceipt.Accepted)
                return;
            Assert.Equal(ReplyReceipt.RetryLater, receipt);
            await Task.Delay(10);
        }

        Assert.Fail("Timed out waiting for durable acceptance.");
    }

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private sealed class NullSnapshotSink : IBattleSnapshotSink
    {
        public void Enqueue(BattleSnapshotRequest request)
        {
        }
    }

    private sealed class StepWaiterSink : IBattleSnapshotSink
    {
        private readonly object gate = new();
        private readonly Dictionary<(int BattleId, int Step), TaskCompletionSource> waiters = new();
        private readonly HashSet<(int BattleId, int Step)> seen = [];

        public void Enqueue(BattleSnapshotRequest request)
        {
            lock (gate)
            {
                var key = (request.BattleId, request.Snapshot.Step);
                seen.Add(key);
                if (waiters.Remove(key, out var waiter))
                    waiter.TrySetResult();
            }
        }

        public Task WaitForStepAsync(int battleId, int step)
        {
            lock (gate)
            {
                var key = (battleId, step);
                if (seen.Contains(key))
                    return Task.CompletedTask;
                if (!waiters.TryGetValue(key, out var waiter))
                {
                    waiter = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    waiters[key] = waiter;
                }
                return waiter.Task;
            }
        }
    }
}
