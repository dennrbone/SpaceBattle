using System.Collections.Immutable;

namespace SpaceBattle.Core;

/// <summary>Accepts runs on the input thread and must be pure. Validate runs on the battle owner.</summary>
public sealed record OrderDefinition(string Id, string Rule)
{
    public ImmutableArray<Type> Arguments { get; init; } = [typeof(IGameItem)];
    public Func<BattleOrder, bool> Accepts { get; init; } =
        order => order.TankerShipId == 0 && order.TransferAmount == 0 && order.Parameters is null;
    public Func<OrderContext, object[]?> Bind { get; init; } = context => [context.Ship.Item];
    public Action<OrderContext> Validate { get; init; } = _ => { };
    public Action<OrderContext, ICommand> Execute { get; init; } = (_, command) => command.Execute();
    public Action<BattleOrder, Dictionary<string, object>> WriteParameters { get; init; } = (order, values) =>
    {
        if (order.Parameters is { } json)
            values.Add("parameters", json);
    };
    public Func<BattleOrder, Dictionary<string, object>, BattleOrder> ReadParameters { get; init; } =
        (order, values) => order with { Parameters = OrderParameters.TakeOptionalJson(values) };

    internal void ValidateRegistration(IReadOnlyDictionary<string, RuleDefinition> rules)
    {
        ArgumentNullException.ThrowIfNull(Accepts);
        ArgumentNullException.ThrowIfNull(Bind);
        ArgumentNullException.ThrowIfNull(Validate);
        ArgumentNullException.ThrowIfNull(Execute);
        ArgumentNullException.ThrowIfNull(WriteParameters);
        ArgumentNullException.ThrowIfNull(ReadParameters);
        if (!rules.TryGetValue(Rule, out var rule) || !Arguments.SequenceEqual(rule.Arguments))
            throw new ArgumentException($"Order '{Id}' requires rule '{Rule}' with matching arguments.");
    }

    internal object? CreateMacro(BattleScope scope, object[] args)
    {
        var context = new OrderContext(scope.Owner, (BattleOrder)args[0], (Ship)args[1]);
        return Bind(context) is { } arguments ? scope.Resolve<ICommand>(Rule, arguments) : null;
    }

    internal object CreateCommand(BattleScope scope, object[] args)
    {
        var order = (BattleOrder)args[0];
        var child = (ICommand?)args[1];
        return new ActionCommand(() =>
        {
            var ship = scope.Owner.ValidateOrderShip(order);
            var context = new OrderContext(scope.Owner, order, ship);
            Validate(context);
            Execute(context, child ?? scope.Resolve<ICommand>($"Orders.{Id}.Macro", order, ship));
        });
    }
}
