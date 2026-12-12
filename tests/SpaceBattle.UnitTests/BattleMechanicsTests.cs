using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public partial class BattleMechanicsTests
{
    [Fact]
    public void InitializesTwoFleetsFromConfigAndExposesBattleSnapshot()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 8,
            Height = 6,
            ShipSpeed = 2,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 5, Rockets: 3),
                new ShipSpawn(11, 1, new(0, 1), 0d, Fuel: 10, Rockets: 0, IsTanker: true),
                new ShipSpawn(20, 2, new(6, 4), Math.PI, Fuel: 4, Rockets: 2),
                new ShipSpawn(21, 2, new(7, 4), Math.PI, Fuel: 9, Rockets: 0, IsTanker: true, Speed: 1)
            ]
        });

        var snapshot = battle.GetSnapshot();
        Assert.Equal(8, snapshot.Width);
        Assert.Equal(6, snapshot.Height);
        Assert.Equal(0, snapshot.Step);
        Assert.Equal(0, battle.Step);
        Assert.Equal(BattleStatus.InProgress, snapshot.Status);
        Assert.Equal(BattleStatus.InProgress, battle.Status);
        Assert.Null(snapshot.WinnerPlayerId);
        Assert.Null(battle.WinnerPlayerId);
        Assert.Equal(4, snapshot.Ships.Count);
        Assert.Empty(snapshot.Rockets);
        Assert.Empty(snapshot.Meteorites);

        var p1Fighter = Assert.Single(snapshot.Ships, ship => ship.ShipId == 10);
        Assert.Equal((1, new Vector2D(1, 1), 0d, new Vector2D(2, 0), 5, 3, false, true),
            (p1Fighter.PlayerId, p1Fighter.Position, p1Fighter.Direction, p1Fighter.Velocity, p1Fighter.Fuel, p1Fighter.Rockets, p1Fighter.IsTanker, p1Fighter.IsActive));

        var p2Tanker = Assert.Single(snapshot.Ships, ship => ship.ShipId == 21);
        Assert.Equal((2, new Vector2D(7, 4), Math.PI, new Vector2D(-1, 0), 9, 0, true, true),
            (p2Tanker.PlayerId, p2Tanker.Position, p2Tanker.Direction, p2Tanker.Velocity, p2Tanker.Fuel, p2Tanker.Rockets, p2Tanker.IsTanker, p2Tanker.IsActive));

        Assert.Equal(
            [BattleEventKind.BattleObjectsCreated, BattleEventKind.BattleStarted],
            battle.Events.Select(e => e.Kind).ToArray());
    }

    [Fact]
    public void EmitsStateChangeEventsOnlyAfterUpdatingBattleState()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 6,
            Height = 6,
            ShipSpeed = 1,
            RocketSpeed = 2,
            MovementFuelCost = 1,
            RocketAmmoCost = 1,
            RefuelEnabled = true,
            MaxFuelTransfer = 3,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(1, 1), 0d, Fuel: 2, Rockets: 2),
                new ShipSpawn(11, 1, new(0, 1), 0d, Fuel: 5, IsTanker: true),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 2)
            ]
        });

        var observed = new List<BattleEventKind>();
        battle.EventRecorded += battleEvent =>
        {
            var snapshot = battle.GetSnapshot();
            if (battleEvent.Kind == BattleEventKind.ShipPositionChanged)
            {
                observed.Add(battleEvent.Kind);
                Assert.Equal(new Vector2D(2, 1), snapshot.Ships.Single(s => s.ShipId == 10).Position);
                Assert.Equal(1, snapshot.Ships.Single(s => s.ShipId == 10).Fuel);
            }
            else if (battleEvent.Kind == BattleEventKind.ShipDirectionChanged)
            {
                observed.Add(battleEvent.Kind);
                Assert.Equal(Math.PI / 2, snapshot.Ships.Single(s => s.ShipId == 10).Direction, 6);
            }
            else if (battleEvent.Kind == BattleEventKind.RocketFired)
            {
                observed.Add(battleEvent.Kind);
                Assert.Single(snapshot.Rockets);
                Assert.Equal(1, snapshot.Ships.Single(s => s.ShipId == 10).Rockets);
            }
            else if (battleEvent.Kind == BattleEventKind.FuelTransferred)
            {
                observed.Add(battleEvent.Kind);
                Assert.Equal(4, snapshot.Ships.Single(s => s.ShipId == 10).Fuel);
                Assert.Equal(2, snapshot.Ships.Single(s => s.ShipId == 11).Fuel);
            }
        };

        battle.Submit(BattleOrder.Move(1, 10));
        battle.Submit(BattleOrder.RotateCounterClockwise(1, 10));
        battle.Submit(BattleOrder.Fire(1, 10));
        battle.Submit(BattleOrder.Refuel(1, 10, 11, 3));

        while (battle.ProcessNextCommand() is { } outcome)
            Assert.True(outcome.Succeeded);

        Assert.Equal(
            [
                BattleEventKind.ShipPositionChanged,
                BattleEventKind.ShipDirectionChanged,
                BattleEventKind.RocketFired,
                BattleEventKind.FuelTransferred
            ],
            observed);
    }

    [Fact]
    public void RejectsInvalidBattleConfiguration()
    {
        Assert.Throws<ArgumentNullException>(() => new Battle(null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { ShipSpeed = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RocketSpeed = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { MeteoriteSpeed = -1 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RotationStepRadians = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RocketAmmoCost = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { RefuelEnabled = true, MaxFuelTransfer = 0 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig { MeteoriteSpawnPeriod = 0 }));
        Assert.Throws<ArgumentException>(() => new Battle(new BattleConfig { MeteoriteSpawnPeriod = 2 }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            Width = 3,
            Height = 3,
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new MeteoriteSpawn(new(3, 0), 0d)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            Width = 3,
            Height = 3,
            InitialShips = [new ShipSpawn(1, 1, new(3, 0), 0d, Fuel: 0)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            InitialShips = [new ShipSpawn(1, 1, new(0, 0), 0d, Fuel: 0, Speed: -1)]
        }));
        Assert.Throws<ArgumentOutOfRangeException>(() => new Battle(new BattleConfig
        {
            InitialShips = [new ShipSpawn(1, 1, new(0, 0), 0d, Fuel: 0, Rockets: -1)]
        }));
    }
}
