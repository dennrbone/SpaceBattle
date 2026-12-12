namespace SpaceBattle.Core;

public sealed partial class Battle
{
    public void Submit(MovementOrder order) => Submit(BattleOrder.Move(order.PlayerId, order.ShipId));

    public void Submit(BattleOrder order)
    {
        orders.Enqueue(order);
        RecordEvent(new BattleEvent(BattleEventKind.OrderReceived, order.PlayerId, order.ShipId));
    }

    public (MovementOrder Order, OrderResult Result)? ProcessNextOrder() =>
        ProcessNextCommand() is { } outcome
            ? (new MovementOrder(outcome.Order.PlayerId, outcome.Order.ShipId), outcome.Result)
            : null;

    public OrderOutcome? ProcessNextCommand()
    {
        if (!orders.TryDequeue(out var order))
            return null;

        if (Status != BattleStatus.InProgress)
            return Reject(order, OrderResult.BattleFinished);

        if (!ships.TryGetValue(order.ShipId, out var ship))
            return Reject(order, OrderResult.ShipNotFound);

        if (ship.PlayerId != order.PlayerId)
            return Reject(order, OrderResult.ShipNotOwnedByPlayer);

        if (!ship.IsActive)
            return Reject(order, OrderResult.ShipDisabled);

        try
        {
            scope.Resolve<ICommand>($"Orders.{order.Kind}", ship, order).Execute();
            return new OrderOutcome(order, OrderResult.Executed);
        }
        catch (OrderRejectedException error)
        {
            return Reject(order, error.Reason);
        }
    }

    private void RegisterOrderHandlers()
    {
        scope.Register("Orders.Move", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("Movement", ship.Item).Execute();
            RecordEvent(new BattleEvent(BattleEventKind.ShipPositionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
        }));

        scope.Register("Orders.RotateClockwise", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("RotateClockwise", ship.Item).Execute();
            RecordEvent(new BattleEvent(BattleEventKind.ShipDirectionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
        }));

        scope.Register("Orders.RotateCounterClockwise", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("RotateCounterClockwise", ship.Item).Execute();
            RecordEvent(new BattleEvent(BattleEventKind.ShipDirectionChanged, ship.PlayerId, ship.Id, Position: ship.Position));
        }));

        scope.Register("Orders.Fire", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            active.Resolve<ICommand>("Fire", ship.Item).Execute();
            var armed = active.Resolve<IArmedObjectAdapterFactory>("IArmedObject.AdapterFactory").Create(ship.Item);
            var pending = armed.PendingRocket;
            var rocket = new Rocket(nextObjectId++, pending.OwnerPlayerId, pending.Position, pending.Direction, config.RocketSpeed);
            rockets.Add(rocket);
            RecordEvent(new BattleEvent(BattleEventKind.RocketFired, ship.PlayerId, ship.Id, ObjectId: rocket.Id, Position: rocket.Position));
        }));

        scope.Register("Orders.Refuel", (active, args) => new ActionCommand(() =>
        {
            var ship = (Ship)args[0];
            var order = (BattleOrder)args[1];
            if (!config.RefuelEnabled)
                throw new RefuelDisabledException();

            if (order.TankerShipId == ship.Id
                || !ships.TryGetValue(order.TankerShipId, out var tanker)
                || tanker.PlayerId != order.PlayerId
                || !tanker.IsActive
                || !tanker.IsTanker)
                throw new TankerUnavailableException();

            var fuelBefore = ship.Fuel;
            active.Register("FuelTransferRequest", (_, _) => new FuelTransferRequest(order.TransferAmount));
            active.Resolve<ICommand>("Commands.TransferFuel", ship.Item, tanker.Item).Execute();
            var transferred = ship.Fuel - fuelBefore;
            RecordEvent(new BattleEvent(BattleEventKind.FuelTransferred, ship.PlayerId, ship.Id, tanker.Id, Amount: transferred));
        }));
    }

    private OrderOutcome Reject(BattleOrder order, OrderResult reason)
    {
        RecordEvent(new BattleEvent(BattleEventKind.OrderRejected, order.PlayerId, order.ShipId, RejectionReason: reason));
        return new OrderOutcome(order, reason);
    }
}

public readonly record struct MovementOrder(int PlayerId, int ShipId);

public enum OrderResult
{
    Executed,
    ShipNotFound,
    ShipNotOwnedByPlayer,
    InsufficientFuel,
    OutsideBattlefield,
    ShipDisabled,
    BattleFinished,
    InsufficientRockets,
    RefuelDisabled,
    TankerUnavailable,
    InvalidRefuelAmount,
    ShipNotMoving
}
