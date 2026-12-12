namespace SpaceBattle.Core;

internal sealed class DestroyCollidingShipsCommand(
    IReadOnlyList<Ship> collidingShips,
    Action<Ship> disableShip,
    Action<BattleEvent> recordEvent) : ICommand
{
    public void Execute()
    {
        recordEvent(new BattleEvent(BattleEventKind.CollisionDetected, Position: collidingShips[0].Position));
        foreach (var ship in collidingShips)
            disableShip(ship);
    }
}

internal sealed class BounceCollidingShipsCommand(
    IReadOnlyList<Ship> collidingShips,
    IReadOnlyList<Ship> allActiveShips,
    Battlefield field,
    BattleScope scope,
    RotationSettings rotation,
    Action<BattleEvent> recordEvent) : ICommand
{
    public void Execute()
    {
        var collisionCell = collidingShips[0].Position;
        recordEvent(new BattleEvent(BattleEventKind.CollisionDetected, Position: collisionCell));

        var ordered = collidingShips.OrderBy(ship => ship.Id).ToArray();
        var collidingIds = ordered.Select(ship => ship.Id).ToHashSet();
        var occupied = allActiveShips
            .Where(ship => !collidingIds.Contains(ship.Id))
            .Select(ship => ship.Position)
            .ToHashSet();

        var rotatableFactory = scope.Resolve<IRotatableObjectAdapterFactory>("IRotatableObject.AdapterFactory");
        var movingFactory = scope.Resolve<IMovingObjectAdapterFactory>("IMovingObject.AdapterFactory");
        var halfTurn = rotation.DirectionCount / 2;

        foreach (var ship in ordered)
        {
            var rotatable = rotatableFactory.Create(ship.Item);
            var nextStep = rotation.AdvanceStep(rotatable.DirectionStep, halfTurn);
            rotatable.DirectionStep = nextStep;
            rotatable.Direction = rotation.ComputeAngle(rotatable.BaseDirection, nextStep);
            recordEvent(new BattleEvent(BattleEventKind.ShipDirectionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
        }

        foreach (var ship in ordered)
        {
            var velocity = ship.Velocity;
            var preferredX = (long)ship.Position.X + velocity.X;
            var preferredY = (long)ship.Position.Y + velocity.Y;
            if (field.Contains(preferredX, preferredY))
            {
                var preferred = new Vector2D((int)preferredX, (int)preferredY);
                if (!occupied.Contains(preferred))
                {
                    scope.Resolve<ICommand>("StraightMove", ship.Item).Execute();
                    occupied.Add(preferred);
                    recordEvent(new BattleEvent(BattleEventKind.ShipPositionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
                    continue;
                }
            }

            var fallback = FindFreeCell(field, collisionCell, occupied);
            occupied.Add(fallback);
            if (fallback != ship.Position)
            {
                movingFactory.Create(ship.Item).Position = fallback;
                recordEvent(new BattleEvent(BattleEventKind.ShipPositionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
            }
        }
    }

    private static Vector2D FindFreeCell(Battlefield field, Vector2D origin, HashSet<Vector2D> occupied)
    {
        var best = origin;
        var bestDistance = int.MaxValue;
        for (var x = 0; x < field.Width; x++)
        {
            for (var y = 0; y < field.Height; y++)
            {
                var candidate = new Vector2D(x, y);
                if (occupied.Contains(candidate))
                    continue;

                var distance = Math.Abs(x - origin.X) + Math.Abs(y - origin.Y);
                if (distance < bestDistance)
                {
                    bestDistance = distance;
                    best = candidate;
                }
            }
        }

        return best;
    }
}
