namespace SpaceBattle.Core;

internal sealed record BattleCheckpoint(
    BattleConfig Config,
    BattleSnapshot State,
    ShipMotion[] Motion,
    int NextObjectId,
    int MeteoriteSpawnIndex,
    BattleEvent[] Events);

internal sealed record ShipMotion(double Speed, double BaseDirection, int DirectionStep);

public sealed partial class Battle
{
    internal BattleCheckpoint CaptureCheckpoint()
    {
        if (config.CollisionStrategies is not null)
            throw new InvalidOperationException("A battle with in-memory collision strategies cannot be saved.");

        // The server captures checkpoints after draining commands for the current tick.
        return new BattleCheckpoint(config, GetSnapshot(), ships.Values.Select(ship => new ShipMotion(
            (double)ship.Item.GetValue("Speed"),
            (double)ship.Item.GetValue("BaseDirection"),
            (int)ship.Item.GetValue("DirectionStep"))).ToArray(), nextObjectId, meteoriteSpawnIndex, events.ToArray());
    }

    internal static Battle RestoreCheckpoint(BattleCheckpoint checkpoint)
    {
        var config = checkpoint.Config;
        var state = checkpoint.State;
        var battle = new Battle(config with { InitialShips = [] })
        {
            step = state.Step,
            Status = state.Status,
            WinnerPlayerId = state.WinnerPlayerId,
            nextObjectId = checkpoint.NextObjectId,
            meteoriteSpawnIndex = checkpoint.MeteoriteSpawnIndex
        };

        for (var index = 0; index < state.Ships.Count; index++)
        {
            var saved = state.Ships[index];
            var motion = checkpoint.Motion[index];
            var ship = new Ship(saved.ShipId, saved.PlayerId, saved.Position, saved.Direction,
                motion.Speed, saved.Fuel, saved.Rockets, saved.IsTanker) { IsActive = saved.IsActive };
            ship.Item.SetValue("BaseDirection", motion.BaseDirection);
            ship.Item.SetValue("DirectionStep", motion.DirectionStep);
            battle.ships.Add(ship.Id, ship);
        }

        foreach (var rocket in state.Rockets)
            battle.rockets.Add(new Rocket(rocket.Id, rocket.OwnerPlayerId, rocket.Position, rocket.Direction, config.RocketSpeed));

        foreach (var meteorite in state.Meteorites)
            battle.meteorites.Add(new Meteorite(meteorite.Id, meteorite.Position, meteorite.Direction, config.MeteoriteSpeed));

        battle.events.Clear();
        battle.events.AddRange(checkpoint.Events);
        return battle;
    }
}
