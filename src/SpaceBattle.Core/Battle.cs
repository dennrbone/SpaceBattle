namespace SpaceBattle.Core;

public sealed class Battle
{
    private readonly Battlefield field;
    private readonly BattleScope scope;
    private readonly Dictionary<int, Ship> ships = new();
    private readonly Queue<MovementOrder> orders = new();

    public Battle(int width, int height, int? movementFuelCost = null, string? movementJson = null)
    {
        field = new Battlefield(width, height);
        scope = new BattleScope(field, movementFuelCost, movementJson);
    }

    public Ship AddShip(int shipId, int playerId, Vector2D position, Vector2D velocity, int fuel)
    {
        if (!field.Contains(position.X, position.Y))
            throw new ArgumentOutOfRangeException(nameof(position));

        var ship = new Ship(playerId, position, velocity, fuel);
        ships.Add(shipId, ship);
        return ship;
    }

    public void Submit(MovementOrder order) => orders.Enqueue(order);

    public (MovementOrder Order, OrderResult Result)? ProcessNextOrder()
    {
        if (!orders.TryDequeue(out var order))
            return null;

        if (!ships.TryGetValue(order.ShipId, out var ship))
            return (order, OrderResult.ShipNotFound);

        if (ship.PlayerId != order.PlayerId)
            return (order, OrderResult.ShipNotOwnedByPlayer);

        var movement = scope.Resolve<ICommand>("Movement", ship.Item);
        try
        {
            movement.Execute();
            return (order, OrderResult.Executed);
        }
        catch (InsufficientFuelException)
        {
            return (order, OrderResult.InsufficientFuel);
        }
        catch (OutsideBattlefieldException)
        {
            return (order, OrderResult.OutsideBattlefield);
        }
    }
}

public readonly record struct MovementOrder(int PlayerId, int ShipId);

public enum OrderResult
{
    Executed,
    ShipNotFound,
    ShipNotOwnedByPlayer,
    InsufficientFuel,
    OutsideBattlefield
}
