using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleAgentEndpointTests
{
    [Fact]
    public async Task ScriptedDuelAliceWinsAfterMovingTurningCounterClockwiseAndFiring()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 20,
            Height = 20,
            ShipSpeed = 1,
            RocketSpeed = 2,
            RotationStepRadians = Math.PI / 2,
            MovementFuelCost = 1,
            RocketAmmoCost = 1,
            InitialShips =
            [
                new(10, alice.PlayerId, new(2, 2), 0, Fuel: 5, Rockets: 1),
                new(20, bob.PlayerId, new(3, 10), Math.PI, Fuel: 5, Rockets: 1)
            ],
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(0, 16), 0)]
        });

        using var firstTick = HoldTick(battle, 1);
        var game = Start(battle);
        await firstTick.Entered.WaitAsync(Token);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        var initial = await Task.WhenAll(a.Snapshot(0), b.Snapshot(0));
        Assert.Equal(new Vector2D(2, 2), initial[0].Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(new Vector2D(3, 10), initial[1].Ships.Single(s => s.ShipId == 20).Position);

        // Bob stays connected without replying. Even an empty packet would count as a reply.
        await SendUntilAccepted(a, 0,
        [
            new { ShipId = 10, Kind = "Move" },
            new { ShipId = 10, Kind = "RotateCounterClockwise" },
            new { ShipId = 10, Kind = "Fire" }
        ]);
        firstTick.Release();

        var final = await game.Completion.WaitAsync(Token);
        Assert.Equal(BattleEndReason.Natural, game.EndReason);
        Assert.Equal(BattleStatus.Won, final.Status);
        Assert.Equal(alice.PlayerId, final.WinnerPlayerId);
        Assert.InRange(final.Step, 1, 10);

        var attacker = final.Ships.Single(s => s.ShipId == 10);
        var target = final.Ships.Single(s => s.ShipId == 20);
        Assert.Equal(new Vector2D(3, 2), attacker.Position);
        Assert.Equal(Math.PI / 2, attacker.Direction, precision: 10);
        Assert.Equal(4, attacker.Fuel);
        Assert.Equal(0, attacker.Rockets);
        Assert.True(attacker.IsActive);
        Assert.Equal(new Vector2D(3, 10), target.Position);
        Assert.False(target.IsActive);

        var actions = battle.Events
            .Where(e => e.ShipId == 10 && e.Kind is BattleEventKind.ShipPositionChanged
                or BattleEventKind.ShipDirectionChanged or BattleEventKind.RocketFired)
            .Select(e => e.Kind);
        Assert.Equal([BattleEventKind.ShipPositionChanged, BattleEventKind.ShipDirectionChanged,
            BattleEventKind.RocketFired], actions);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.RocketFired);
        Assert.DoesNotContain(battle.Events, e => e.Kind == BattleEventKind.OrderRejected);

        await Task.WhenAll(a.Finished("won", "natural", final.Step, alice.PlayerId),
            b.Finished("won", "natural", final.Step, alice.PlayerId));
    }

    [Fact]
    public async Task ScriptedDuelBobWinsAfterMovingTurningClockwiseAndFiring()
    {
        var battle = new Battle(new BattleConfig
        {
            Width = 20,
            Height = 20,
            ShipSpeed = 1,
            RocketSpeed = 2,
            RotationStepRadians = Math.PI / 2,
            MovementFuelCost = 1,
            RocketAmmoCost = 1,
            InitialShips =
            [
                new(10, alice.PlayerId, new(9, 10), 0, Fuel: 5, Rockets: 1),
                new(20, bob.PlayerId, new(10, 2), Math.PI, Fuel: 5, Rockets: 1)
            ],
            MeteoriteSpawnPeriod = 1,
            MeteoriteSpawns = [new(new(0, 16), 0)]
        });

        using var firstTick = HoldTick(battle, 1);
        var game = Start(battle);
        await firstTick.Entered.WaitAsync(Token);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        var initial = await Task.WhenAll(a.Snapshot(0), b.Snapshot(0));
        Assert.Equal(new Vector2D(9, 10), initial[0].Ships.Single(s => s.ShipId == 10).Position);
        Assert.Equal(new Vector2D(10, 2), initial[1].Ships.Single(s => s.ShipId == 20).Position);

        await SendUntilAccepted(b, 0,
        [
            new { ShipId = 20, Kind = "Move" },
            new { ShipId = 20, Kind = "RotateClockwise" },
            new { ShipId = 20, Kind = "Fire" }
        ]);
        firstTick.Release();

        var final = await game.Completion.WaitAsync(Token);
        Assert.Equal(BattleEndReason.Natural, game.EndReason);
        Assert.Equal(BattleStatus.Won, final.Status);
        Assert.Equal(bob.PlayerId, final.WinnerPlayerId);
        Assert.InRange(final.Step, 1, 10);

        var attacker = final.Ships.Single(s => s.ShipId == 20);
        var target = final.Ships.Single(s => s.ShipId == 10);
        Assert.Equal(new Vector2D(9, 2), attacker.Position);
        Assert.Equal(Math.PI / 2, attacker.Direction, precision: 10);
        Assert.Equal(4, attacker.Fuel);
        Assert.Equal(0, attacker.Rockets);
        Assert.True(attacker.IsActive);
        Assert.Equal(new Vector2D(9, 10), target.Position);
        Assert.False(target.IsActive);

        var actions = battle.Events
            .Where(e => e.ShipId == 20 && e.Kind is BattleEventKind.ShipPositionChanged
                or BattleEventKind.ShipDirectionChanged or BattleEventKind.RocketFired)
            .Select(e => e.Kind);
        Assert.Equal([BattleEventKind.ShipPositionChanged, BattleEventKind.ShipDirectionChanged,
            BattleEventKind.RocketFired], actions);
        Assert.Single(battle.Events, e => e.Kind == BattleEventKind.RocketFired);
        Assert.DoesNotContain(battle.Events, e => e.Kind == BattleEventKind.OrderRejected);

        await Task.WhenAll(a.Finished("won", "natural", final.Step, bob.PlayerId),
            b.Finished("won", "natural", final.Step, bob.PlayerId));
    }
}
