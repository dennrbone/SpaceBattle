namespace SpaceBattle.Core;

public sealed partial class Battle
{
    public BattleStepResult AdvanceStep()
    {
        if (Status != BattleStatus.InProgress)
            return new BattleStepResult(step, Status, WinnerPlayerId);

        step++;
        AdvanceMeteorites();
        SpawnPeriodicMeteorite();
        AdvanceRockets();
        ResolveShipCollisions();
        DetermineOutcome();
        return new BattleStepResult(step, Status, WinnerPlayerId);
    }

    private void RegisterCollisionHandlers(BattleConfig battleConfig)
    {
        scope.Register("Collisions.Ship.Destroy", (_, args) =>
            new DestroyCollidingShipsCommand((IReadOnlyList<Ship>)args[0], DisableShip, RecordEvent));

        scope.Register("Collisions.Ship.Bounce", (active, args) =>
            new BounceCollidingShipsCommand(
                (IReadOnlyList<Ship>)args[0],
                ships.Values.Where(ship => ship.IsActive).ToArray(),
                field,
                active,
                rotation,
                RecordEvent));

        if (battleConfig.CollisionStrategies is not null)
        {
            foreach (var (key, factory) in battleConfig.CollisionStrategies)
                scope.Register(key, (_, args) => factory((IReadOnlyList<Ship>)args[0]));
        }
    }

    private void AdvanceMeteorites()
    {
        for (var i = meteorites.Count - 1; i >= 0; i--)
        {
            var meteorite = meteorites[i];
            var start = meteorite.Position;
            var velocity = meteorite.Velocity;
            try
            {
                scope.Resolve<ICommand>("StraightMove", meteorite.Item).Execute();
                RecordEvent(new BattleEvent(BattleEventKind.MeteoriteMoved, ObjectId: meteorite.Id, Position: meteorite.Position));
            }
            catch (OutsideBattlefieldException)
            {
                meteorites.RemoveAt(i);
            }

            foreach (var cell in EnumerateStepCells(start, velocity))
                HitShipsWithMeteorite(meteorite.Id, cell);
        }
    }

    private void SpawnPeriodicMeteorite()
    {
        if (config.MeteoriteSpawnPeriod is not int period || step % period != 0)
            return;

        var spawn = config.MeteoriteSpawns[meteoriteSpawnIndex % config.MeteoriteSpawns.Count];
        meteoriteSpawnIndex++;
        var meteorite = new Meteorite(nextObjectId++, spawn.Position, spawn.Direction, config.MeteoriteSpeed);
        meteorites.Add(meteorite);
        RecordEvent(new BattleEvent(BattleEventKind.MeteoriteSpawned, ObjectId: meteorite.Id, Position: meteorite.Position));
        HitShipsWithMeteorite(meteorite.Id, meteorite.Position);
    }

    private void HitShipsWithMeteorite(int meteoriteId, Vector2D cell)
    {
        var hitShips = ships.Values.Where(ship => ship.IsActive && ship.Position == cell).ToArray();
        if (hitShips.Length == 0)
            return;

        RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, ObjectId: meteoriteId, Position: cell));
        foreach (var ship in hitShips)
            DisableShip(ship);
    }

    private void AdvanceRockets()
    {
        for (var i = rockets.Count - 1; i >= 0; i--)
        {
            var rocket = rockets[i];
            var start = rocket.Position;
            var velocity = rocket.Velocity;
            var hit = false;

            foreach (var cell in EnumerateStepCells(start, velocity))
            {
                var hitShips = ships.Values
                    .Where(ship => ship.IsActive
                        && ship.Position == cell
                        && (config.AllowFriendlyFire || ship.PlayerId != rocket.OwnerPlayerId))
                    .ToArray();
                if (hitShips.Length == 0)
                    continue;

                rockets.RemoveAt(i);
                RecordEvent(new BattleEvent(BattleEventKind.CollisionDetected, ObjectId: rocket.Id, Position: cell));
                foreach (var ship in hitShips)
                    DisableShip(ship);
                hit = true;
                break;
            }

            if (hit)
                continue;

            try
            {
                scope.Resolve<ICommand>("StraightMove", rocket.Item).Execute();
            }
            catch (OutsideBattlefieldException)
            {
                rockets.RemoveAt(i);
            }
        }
    }

    private static IEnumerable<Vector2D> EnumerateStepCells(Vector2D start, Vector2D velocity)
    {
        var steps = Math.Max(Math.Abs(velocity.X), Math.Abs(velocity.Y));
        for (var s = 1; s <= steps; s++)
        {
            var x = start.X + (int)Math.Round(velocity.X * (s / (double)steps));
            var y = start.Y + (int)Math.Round(velocity.Y * (s / (double)steps));
            yield return new Vector2D(x, y);
        }
    }

    private void ResolveShipCollisions()
    {
        var collidingGroups = ships.Values
            .Where(ship => ship.IsActive)
            .GroupBy(ship => ship.Position)
            .Where(group => group.Count() > 1)
            .Select(group => group.ToArray())
            .ToArray();

        foreach (var group in collidingGroups)
            scope.Resolve<ICommand>("Collisions.Ship", (object)group).Execute();
    }

    private void DisableShip(Ship ship)
    {
        ship.IsActive = false;
        RecordEvent(new BattleEvent(BattleEventKind.ShipDisabled, ship.PlayerId, ship.Id, Position: ship.Position));
    }

    private void DetermineOutcome()
    {
        var totalPlayers = ships.Values.Select(ship => ship.PlayerId).Distinct().Count();
        if (totalPlayers < 2)
            return;

        var survivingPlayers = ships.Values
            .Where(ship => ship.IsActive)
            .Select(ship => ship.PlayerId)
            .Distinct()
            .ToArray();

        if (survivingPlayers.Length == 1)
        {
            Status = BattleStatus.Won;
            WinnerPlayerId = survivingPlayers[0];
            RecordEvent(new BattleEvent(BattleEventKind.WinnerDetermined, PlayerId: WinnerPlayerId));
        }
        else if (survivingPlayers.Length == 0)
        {
            Status = BattleStatus.Draw;
            RecordEvent(new BattleEvent(BattleEventKind.BattleDrawn));
        }
    }
}
