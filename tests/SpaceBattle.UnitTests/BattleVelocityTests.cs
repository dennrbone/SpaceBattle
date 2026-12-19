using System.Text.Json;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public class BattleVelocityTests
{
    [Fact]
    public async Task BattlesUseTheirOwnVelocityForMovementTrajectoriesAndSnapshots()
    {
        var northbound = new Battle(CreateConfig(), scope => RegisterVelocity(scope, new(0, 3)));
        var southbound = new Battle(CreateConfig(), scope => RegisterVelocity(scope, new(0, -3)));

        await Task.WhenAll(
            Task.Run(() => VerifyMovement(northbound, 1)),
            Task.Run(() => VerifyMovement(southbound, -1)));

        static void VerifyMovement(Battle battle, int direction)
        {
            var velocity = new Vector2D(0, 3 * direction);
            var shooter = battle.AddShip(10, 1, new(2, 10), new(1, 0), 0);
            var rocketTarget = battle.AddShip(20, 2, new(2, 10 + 7 * direction), new(1, 0), 0);
            var meteoriteTarget = battle.AddShip(21, 2, new(8, 10 + direction), new(1, 0), 0);
            battle.AddShip(22, 2, new(15, 15), new(1, 0), 0);

            Execute(battle, BattleOrder.Move(1, 10));
            Assert.Equal(new Vector2D(2, 10 + 3 * direction), shooter.Position);
            Assert.Equal(velocity, shooter.Velocity);
            Execute(battle, BattleOrder.Fire(1, 10));

            battle.AdvanceStep();
            var first = battle.GetSnapshot();
            Assert.All(first.Ships, ship => Assert.Equal(velocity, ship.Velocity));
            var rocket = Assert.Single(first.Rockets);
            Assert.Equal((new Vector2D(2, 10 + 6 * direction), velocity), (rocket.Position, rocket.Velocity));
            var meteorite = Assert.Single(first.Meteorites);
            Assert.Equal((new Vector2D(8, 10), velocity), (meteorite.Position, meteorite.Velocity));

            battle.AdvanceStep();
            var second = battle.GetSnapshot();
            Assert.Empty(second.Rockets);
            Assert.False(rocketTarget.IsActive);
            Assert.False(meteoriteTarget.IsActive);
            Assert.Equal(new Vector2D(8, 10 + 3 * direction),
                second.Meteorites.Single(item => item.Id == meteorite.Id).Position);
            Assert.Contains(battle.Events, entry => entry.Kind == BattleEventKind.CollisionDetected &&
                entry.ObjectId == rocket.Id && entry.Position == rocketTarget.Position);
            Assert.Contains(battle.Events, entry => entry.Kind == BattleEventKind.CollisionDetected &&
                entry.ObjectId == meteorite.Id && entry.Position == meteoriteTarget.Position);
        }
    }

    [Fact]
    public void ShipBounceUsesTheScopedVelocityAfterTurning()
    {
        var config = new BattleConfig
        {
            ShipCollisionBehavior = ShipCollisionBehavior.Bounce,
            InitialShips =
            [
                new ShipSpawn(10, 1, new(5, 5), 0, Fuel: 0),
                new ShipSpawn(20, 2, new(5, 5), Math.PI, Fuel: 0)
            ]
        };
        var battle = new Battle(config, scope => scope.Register("IMovingObject.Velocity", (_, args) =>
        {
            var item = (IGameItem)args[0];
            var direction = (double)item.GetValue(nameof(Ship.Direction));
            return new Vector2D(0, Math.Cos(direction) > 0 ? 3 : -3);
        }));

        battle.AdvanceStep();

        var snapshot = battle.GetSnapshot();
        Assert.Collection(snapshot.Ships,
            ship => Assert.Equal((Math.PI, new Vector2D(5, 2), new Vector2D(0, -3)),
                (ship.Direction, ship.Position, ship.Velocity)),
            ship => Assert.Equal((2 * Math.PI, new Vector2D(5, 8), new Vector2D(0, 3)),
                (ship.Direction, ship.Position, ship.Velocity)));
    }

    [Fact]
    public void DeserializedObjectsReadVelocityFromTheNewBattleScope()
    {
        var sourceVelocity = new Vector2D(0, 1);
        var restoredVelocity = new Vector2D(1, 0);
        BattleScope? sourceScope = null;
        var source = new Battle(CreateConfig(), scope =>
        {
            sourceScope = scope;
            RegisterVelocity(scope, sourceVelocity);
        });
        source.AddShip(10, 1, new(2, 10), new(1, 0), 0);
        source.AddShip(20, 2, new(15, 15), new(1, 0), 0);
        Execute(source, BattleOrder.Fire(1, 10));
        source.AdvanceStep();

        var json = JsonSerializer.Serialize(GameState.Create(7, 1, 2, source, 2), GameState.Json);
        var saved = JsonSerializer.Deserialize<GameState>(json, GameState.Json)!;
        var restored = saved.Restore(null, scope =>
        {
            Assert.NotSame(sourceScope, scope);
            RegisterVelocity(scope, restoredVelocity);
        });

        Assert.Equal(json, JsonSerializer.Serialize(GameState.Create(7, 1, 2, restored, 2), GameState.Json));
        var before = restored.GetSnapshot();
        Assert.All(before.Ships, ship => Assert.Equal(restoredVelocity, ship.Velocity));
        Assert.Equal(restoredVelocity, Assert.Single(before.Rockets).Velocity);
        Assert.Equal(restoredVelocity, Assert.Single(before.Meteorites).Velocity);
        Assert.Equal(sourceVelocity, Assert.Single(source.GetSnapshot().Rockets).Velocity);

        Execute(restored, BattleOrder.Move(1, 10));
        restored.AdvanceStep();

        var after = restored.GetSnapshot();
        Assert.Equal(new Vector2D(3, 10), after.Ships.Single(ship => ship.ShipId == 10).Position);
        Assert.Equal(new Vector2D(3, 11), Assert.Single(after.Rockets).Position);
        Assert.Equal(new Vector2D(9, 10), after.Meteorites.Single(item => item.Id == before.Meteorites[0].Id).Position);
    }

    private static BattleConfig CreateConfig() => new()
    {
        Width = 20,
        Height = 20,
        ShipSpeed = 2,
        RocketAmmoCost = null,
        MeteoriteSpawnPeriod = 1,
        MeteoriteSpawns = [new(new(8, 10), 0)]
    };

    private static void RegisterVelocity(BattleScope scope, Vector2D velocity) =>
        scope.Register("IMovingObject.Velocity", (_, _) => velocity);

    private static void Execute(Battle battle, BattleOrder order)
    {
        battle.Submit(order);
        Assert.Equal(OrderResult.Executed, battle.ProcessNextCommand()!.Value.Result);
    }
}
