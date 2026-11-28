namespace SpaceBattle.Core;

internal sealed partial class BattleScope
{
    internal delegate object Factory(BattleScope scope, object[] args);

    private static readonly BattleScope shared = CreateShared();
    private readonly Dictionary<string, Factory> factories = new(StringComparer.Ordinal);
    private readonly Dictionary<IGameItem, Dictionary<string, ICommand>> ruleCommands = new(ReferenceEqualityComparer.Instance);
    private readonly BattleScope? parent;

    private BattleScope()
    {
    }

    public BattleScope(Battlefield field, int? movementFuelCost, string? movementJson = null)
    {
        parent = shared;
        var cost = movementFuelCost.GetValueOrDefault();
        ArgumentOutOfRangeException.ThrowIfNegative(cost, nameof(movementFuelCost));

        Register("Battlefield", (_, _) => field);
        Register("Movement.FuelCost", (_, _) => cost);
        ConfigureMovement(movementFuelCost, movementJson);
    }

    public T Resolve<T>(string key, params object[] args) => (T)FindFactory(key)(this, args);

    internal void Register(string key, Factory factory) =>
        Resolve<ICommand>("Ioc.Register", key, factory).Execute();

    private Factory FindFactory(string key)
    {
        if (factories.TryGetValue(key, out var factory))
            return factory;

        return parent?.FindFactory(key) ?? throw new KeyNotFoundException($"IoC key '{key}' is not registered.");
    }

    private ICommand GetOrCreateCommand(IGameItem item, string rule, Func<ICommand> create)
    {
        if (!ruleCommands.TryGetValue(item, out var byRule))
        {
            byRule = new Dictionary<string, ICommand>(StringComparer.Ordinal);
            ruleCommands.Add(item, byRule);
        }

        if (!byRule.TryGetValue(rule, out var command))
        {
            command = create();
            byRule.Add(rule, command);
        }

        return command;
    }

    private static BattleScope CreateShared()
    {
        var scope = new BattleScope();
        scope.factories.Add("Ioc.Register", (active, args) =>
            new ActionCommand(() => active.factories.Add((string)args[0], (Factory)args[1])));

        RegisterMovementDependencies(scope);
        return scope;
    }
}
