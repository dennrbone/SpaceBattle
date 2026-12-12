using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class BattleMechanicsTests
{
    [Fact]
    public void TransfersFuelFromOwnAvailableTankerAndPreservesBalancesOnRejection()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RefuelEnabled = true,
            MaxFuelTransfer = 4,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(12, 1, new(1, 3), 0d, Fuel: 5, IsTanker: false),
                new ShipSpawn(20, 2, new(4, 1), Math.PI, Fuel: 8, IsTanker: true)
            ]
        });

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 3));
        var first = battle.ProcessNextCommand()!.Value;
        Assert.True(first.Succeeded);
        Assert.Equal(4, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(2, battle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 5));
        var partial = battle.ProcessNextCommand()!.Value;
        Assert.True(partial.Succeeded);
        Assert.Equal(6, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(0, battle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);
        var transferEvent = battle.Events.Last(e => e.Kind == BattleEventKind.FuelTransferred);
        Assert.Equal((1, 10, 11, 2), (transferEvent.PlayerId, transferEvent.ShipId, transferEvent.SecondaryShipId, transferEvent.Amount));

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 1));
        var emptyTanker = battle.ProcessNextCommand()!.Value;
        Assert.False(emptyTanker.Succeeded);
        Assert.Equal(OrderResult.InsufficientFuel, emptyTanker.Result);
        Assert.Equal(6, battle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(0, battle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        battle.Submit(BattleOrder.Refuel(1, 10, 11, 0));
        var nonPositive = battle.ProcessNextCommand()!.Value;
        Assert.Equal(OrderResult.InvalidRefuelAmount, nonPositive.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 10, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 99, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 20, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);

        battle.Submit(BattleOrder.Refuel(1, 10, 12, 1));
        Assert.Equal(OrderResult.TankerUnavailable, battle.ProcessNextCommand()!.Value.Result);
        Assert.Equal(5, battle.GetSnapshot().Ships.Single(s => s.ShipId == 12).Fuel);
        Assert.Equal(8, battle.GetSnapshot().Ships.Single(s => s.ShipId == 20).Fuel);
    }

    [Fact]
    public void RejectsRefuelWhenDisabledOrTankerIsDisabled()
    {
        var disabledRuleBattle = new Battle(new BattleConfig
        {
            Width = 5,
            Height = 5,
            RefuelEnabled = false,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(1, 2), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(20, 2, new(4, 4), Math.PI, Fuel: 3)
            ]
        });

        disabledRuleBattle.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        var disabledOutcome = disabledRuleBattle.ProcessNextCommand()!.Value;
        Assert.False(disabledOutcome.Succeeded);
        Assert.Equal(OrderResult.RefuelDisabled, disabledOutcome.Result);
        Assert.Equal(1, disabledRuleBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(5, disabledRuleBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        var destroyedTankerBattle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            RefuelEnabled = true,
            MaxFuelTransfer = 3,
            RocketSpeed = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(0, 0), 0d, Fuel: 1),
                new ShipSpawn(11, 1, new(2, 2), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(20, 2, new(4, 2), Math.PI, Fuel: 3, Rockets: 1)
            ]
        });

        destroyedTankerBattle.Submit(BattleOrder.Fire(2, 20));
        Assert.True(destroyedTankerBattle.ProcessNextCommand()!.Value.Succeeded);
        destroyedTankerBattle.AdvanceStep();
        Assert.False(destroyedTankerBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).IsActive);

        destroyedTankerBattle.Submit(BattleOrder.Refuel(1, 10, 11, 2));
        Assert.Equal(OrderResult.TankerUnavailable, destroyedTankerBattle.ProcessNextCommand()!.Value.Result);
        Assert.Equal(1, destroyedTankerBattle.GetSnapshot().Ships.Single(s => s.ShipId == 10).Fuel);
        Assert.Equal(5, destroyedTankerBattle.GetSnapshot().Ships.Single(s => s.ShipId == 11).Fuel);

        destroyedTankerBattle.Submit(BattleOrder.Move(1, 11));
        Assert.Equal(OrderResult.ShipDisabled, destroyedTankerBattle.ProcessNextCommand()!.Value.Result);
    }
}
