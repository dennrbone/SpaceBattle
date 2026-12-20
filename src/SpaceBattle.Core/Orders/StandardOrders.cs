namespace SpaceBattle.Core;

internal static class StandardOrders
{
    internal static void Register(BattleScope scope)
    {
        scope.RegisterOrder(new("Move", "Movement") { Execute = Change(BattleEventKind.ShipPositionChanged) });
        scope.RegisterOrder(new("RotateClockwise", "RotateClockwise") { Execute = Change(BattleEventKind.ShipDirectionChanged) });
        scope.RegisterOrder(new("RotateCounterClockwise", "RotateCounterClockwise") { Execute = Change(BattleEventKind.ShipDirectionChanged) });
        scope.RegisterOrder(new("Fire", "Fire") { Execute = Fire });
        scope.RegisterOrder(new("Refuel", "Refuel")
        {
            Arguments = [typeof(IGameItem), typeof(IGameItem), typeof(FuelTransferRequest)],
            Accepts = order => order.Parameters is null,
            Bind = context => context.Order.TankerShipId != context.Ship.Id &&
                context.FindShip(context.Order.TankerShipId) is { } tanker
                ? [context.Ship.Item, tanker.Item, new FuelTransferRequest(context.Order.TransferAmount)] : null,
            Validate = ValidateTanker,
            Execute = Refuel,
            WriteParameters = (order, values) =>
            {
                values.Add("tankerShipId", order.TankerShipId);
                values.Add("transferAmount", order.TransferAmount);
            },
            ReadParameters = (order, values) => order with
            {
                TankerShipId = OrderParameters.TakeInt(values, "tankerShipId"),
                TransferAmount = OrderParameters.TakeInt(values, "transferAmount")
            }
        });
    }

    private static Action<OrderContext, ICommand> Change(BattleEventKind kind) => (context, command) =>
    {
        command.Execute();
        var ship = context.Ship;
        var position = (Vector2D)context.Scope.Transactions.GetCurrentValue(ship.Item, nameof(Ship.Position));
        context.Record(new BattleEvent(kind, ship.PlayerId, ship.Id, Position: position));
    };

    private static void Fire(OrderContext context, ICommand command)
    {
        var scope = context.Scope;
        scope.Transactions.Execute(tx =>
        {
            command.Execute();
            var armed = scope.Resolve<IArmedObjectAdapterFactory>("IArmedObject.AdapterFactory")
                .Create(tx.Enlist(context.Ship.Item));
            context.Battle.ScheduleRocket(tx, context.Ship, armed.PendingRocket);
        });
    }

    private static void ValidateTanker(OrderContext context)
    {
        if (!context.Config.RefuelEnabled)
            throw new RefuelDisabledException();
        var order = context.Order;
        if (order.TankerShipId == context.Ship.Id || context.FindShip(order.TankerShipId) is not { } tanker ||
            tanker.PlayerId != order.PlayerId || !tanker.IsActive || !tanker.IsTanker)
            throw new TankerUnavailableException();
    }

    private static void Refuel(OrderContext context, ICommand command)
    {
        var ship = context.Ship;
        var transactions = context.Scope.Transactions;
        var before = (int)transactions.GetCurrentValue(ship.Item, nameof(Ship.Fuel));
        command.Execute();
        var transferred = (int)transactions.GetCurrentValue(ship.Item, nameof(Ship.Fuel)) - before;
        context.Record(new BattleEvent(BattleEventKind.FuelTransferred, ship.PlayerId, ship.Id,
            context.Order.TankerShipId, Amount: transferred));
    }
}
