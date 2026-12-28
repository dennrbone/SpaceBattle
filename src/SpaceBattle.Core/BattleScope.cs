using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;

namespace SpaceBattle.Core;

public sealed class BattleScope
{
    public delegate object? Factory(BattleScope scope, object[] args);

    private static readonly ThreadLocal<BattleScope?> current = new();
    private readonly Dictionary<string, RuleDefinition> rules = new(StringComparer.Ordinal);
    private readonly Dictionary<OrderIdentifier, OrderDefinition> orders = [];
    private readonly Dictionary<string, CommandSignature> signatures = new(StringComparer.Ordinal);
    private readonly Dictionary<Type, ParameterCodec> codecs = [];
    private ILookup<(string Id, string Version), ParameterCodec> propertyCodecs = null!;
    private readonly HashSet<string> transientProperties = new(StringComparer.Ordinal);
    internal IReadOnlyDictionary<string, RuleDefinition> Rules => Shared.rules;
    internal IReadOnlyDictionary<OrderIdentifier, OrderDefinition> Orders => Shared.orders;
    internal IReadOnlyDictionary<Type, ParameterCodec> Codecs => Shared.codecs;
    private BattleScope Shared { get; }
    internal Battle Owner { get; } = null!;
    private bool frozen;
    private readonly Dictionary<string, Factory> factories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> localVersions = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<ICommand, CommandDescriptor> commandDescriptors = new();
    private readonly BattleScopeParent parent = null!;
    private ImmutableDictionary<string, ScopeRegistration> observed = ImmutableDictionary<string, ScopeRegistration>.Empty;
    private ImmutableDictionary<string, ScopeRegistration> registrations = ImmutableDictionary<string, ScopeRegistration>.Empty;
    private BattleScopeState? savedState;
    private bool configuring;

    private BattleScope()
    {
        Shared = this;
        Transactions = new GameTransactionManager();
    }

    public static BattleScope? Current
    {
        get => current.Value;
        internal set => current.Value = value;
    }

    public GameTransactionManager Transactions { get; }

    internal BattleScope(Battlefield field, int? movementFuelCost, string? movementJson = null)
        : this(new BattleConfig { MovementFuelCost = movementFuelCost, MovementJson = movementJson }, field)
    {
    }

    internal BattleScope(BattleConfig config, Battlefield field, Action<BattleScope>? configure = null,
        BattleScopeParent? scopeParent = null, BattleScopeState? restored = null, bool restoring = false, Battle? owner = null)
    {
        Transactions = new GameTransactionManager(config.MaxTransactionLogEntries);
        parent = scopeParent ?? BattleScopeParent.Default;
        Shared = parent.Shared;
        Owner = owner!;
        if (restoring)
        {
            GameState.Require(restored is null || restored.BuiltInVersion == parent.BuiltInVersion, "Unsupported built-in Scope version.");
            registrations = parent.Restore(restored is null ? [] : restored.Shared, out observed);
        }
        else
            observed = registrations = parent.Current;

        Register("Battlefield", (_, _) => field);
        if (config.MovementFuelCost is int fuelCost)
        {
            ArgumentOutOfRangeException.ThrowIfNegative(fuelCost, "movementFuelCost");
            Register(nameof(MovementFuelCost), (_, _) => new MovementFuelCost(fuelCost));
        }
        if (config.RocketAmmoCost is int ammoCost)
            Register(nameof(RocketAmmoCost), (_, _) => new RocketAmmoCost(ammoCost));
        Register("FuelTransferLimit", (_, _) => new FuelTransferLimit(config.MaxFuelTransfer));
        Register("RotationSettings", (_, _) => RotationSettings.FromStep(config.RotationStepRadians));
        Register("IMovingObject.Position.Set", (_, args) => new ActionCommand(() =>
        {
            var destination = (Vector2D)args[1];
            if (!field.Contains(destination.X, destination.Y))
                throw new OutsideBattlefieldException();

            ((IGameItem)args[0]).SetValue(nameof(IMovingObject.Position), destination);
        }));

        configuring = true;
        configure?.Invoke(this);
        configuring = false;
        StandardRules.RegisterLocal(this, config);
        ValidateLocalRegistrations(restored);
        RuleLoader.Load(this, config, restoring);
    }

    public T Resolve<T>(string key, params object?[] args)
    {
        if (!IsRegistered(key, out var factory))
            throw new KeyNotFoundException($"IoC key '{key}' is not registered.");

        var resolved = factory(this, args!);
        if (resolved is ICommand command &&
            key.StartsWith("Commands.", StringComparison.Ordinal) &&
            key != "Commands.Macro" &&
            !commandDescriptors.TryGetValue(command, out _))
        {
            AttachResolvedCommandDescriptor(command, key, args);
        }

        return (T)resolved!;
    }

    internal bool HasRegistration(string key) => IsRegistered(key, out _);
    internal bool HasLocalFactory(string key) => factories.ContainsKey(key);

    internal bool TryGetCommandDescriptor(ICommand command, [NotNullWhen(true)] out CommandDescriptor? descriptor) =>
        commandDescriptors.TryGetValue(command, out descriptor);

    internal void AttachCommandDescriptor(ICommand command, CommandDescriptor descriptor) =>
        commandDescriptors.AddOrUpdate(command, descriptor);

    internal void UpdateCommandId(ICommand command, Guid id)
    {
        if (commandDescriptors.TryGetValue(command, out var existing))
            commandDescriptors.AddOrUpdate(command, existing with { Id = id });
    }

    private void AttachResolvedCommandDescriptor(ICommand command, string key, object?[] args)
    {
        var targets = new List<IGameItem>();
        Dictionary<string, object>? parameters = null;
        HashSet<string>? used = null;
        for (var index = 0; index < args.Length; index++)
        {
            var arg = args[index];
            if (arg is IGameItem item)
                targets.Add(BufferedGameItem.Unwrap(item));
            else if (arg is not null)
            {
                var type = TryGetSignature(key, out var signature) ? signature.Arguments[index] : arg.GetType();
                var (name, value) = ParameterCodec.Write(Codecs, type, arg, used ??= new(StringComparer.Ordinal));
                (parameters ??= new(StringComparer.Ordinal)).Add(name, value);
            }
        }

        commandDescriptors.AddOrUpdate(command, new CommandDescriptor(Guid.NewGuid(), key, targets.ToArray(), parameters));
    }

    internal void RefreshRegistrations()
    {
        var next = parent.Current;
        if (ReferenceEquals(next, observed))
            return;

        // A restored battle keeps its saved versions until this parent publishes an update for those keys.
        foreach (var (key, registration) in next)
        {
            if (!ReferenceEquals(observed.GetValueOrDefault(key), registration))
                registrations = registrations.SetItem(key, registration);
        }
        observed = next;
        savedState = null;
    }

    internal BattleScopeState CaptureRegistrations() => savedState ??= new(
        parent.BuiltInVersion,
        [.. registrations.Values.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new ScopeRegistrationVersion(entry.Key, entry.Version))],
        [.. localVersions.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new ScopeRegistrationVersion(entry.Key, entry.Value))]);

    internal void ValidateLocalRegistrations(BattleScopeState? restored)
    {
        if (restored is not null)
            GameState.Require(!restored.Local.IsDefault && CaptureRegistrations().Local.SequenceEqual(restored.Local),
                "The saved local Scope registrations are unavailable.");
    }

    internal bool TryMoveStraight(IGameItem item)
    {
        try
        {
            Resolve<ICommand>("StraightMove", item).Execute();
            return true;
        }
        catch (ShipNotMovingException)
        {
            return false;
        }
    }

    internal void Register(string key, Factory factory, string? version = null) =>
        Resolve<ICommand>("Ioc.Register", key, factory, version).Execute();

    internal bool TryGetSignature(string key, [NotNullWhen(true)] out CommandSignature? signature)
    {
        if (signatures.TryGetValue(key, out signature) || Shared.signatures.TryGetValue(key, out signature))
            return true;
        signature = registrations.ContainsKey(key) ? StandardRules.LegacyOperation(this, key) : null;
        return signature is not null;
    }

    public void RegisterCommand(string key, Func<BattleScope, object[], ICommand> factory, string[] compatibleRules, string[] dependencies,
        Type[] arguments, string? version = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (!key.StartsWith("Commands.", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(key["Commands.".Length..]))
            throw new ArgumentException($"Invalid operation key '{key}'.");
        RegisterOperation(key, factory, compatibleRules, dependencies, arguments, version);
        foreach (var rule in compatibleRules)
            Register($"RuleOperations.{rule}.{key}", (_, _) => true);
        var metadata = signatures[key];
        Register($"CommandDependencies.{key}", (_, _) => metadata.Dependencies.ToArray());
    }

    internal void RegisterOperation(string key, Func<BattleScope, object[], ICommand> factory, string[] compatibleRules,
        string[] dependencies, Type[] arguments, string? version = null)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(arguments);
        foreach (var type in arguments)
            ArgumentNullException.ThrowIfNull(type, key);
        foreach (var name in compatibleRules.Concat(dependencies))
            ArgumentException.ThrowIfNullOrWhiteSpace(name, key);
        if (factories.ContainsKey(key))
            throw new ArgumentException($"Duplicate command '{key}'.");
        var signature = new CommandSignature([.. arguments], [.. compatibleRules], [.. dependencies]);
        Register(key, (active, args) =>
        {
            CommandSignature.Check(key, signature.Arguments, args);
            return factory(active, args);
        }, version);
        signatures.Add(key, signature);
    }

    public void RegisterParameter<T>(string name, Func<T, object> encode, Func<object, T> decode) where T : notnull =>
        RegisterParameter(name, encode, decode, "1");

    public void RegisterParameter<T>(string name, Func<T, object> encode, Func<object, T> decode,
        string version = "1", string? propertyTypeId = null) where T : notnull
    {
        CheckSharedSetup();
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(encode);
        ArgumentNullException.ThrowIfNull(decode);
        ArgumentException.ThrowIfNullOrWhiteSpace(version);
        propertyTypeId ??= name;
        ArgumentException.ThrowIfNullOrWhiteSpace(propertyTypeId);
        codecs.Add(typeof(T), new(typeof(T), name, propertyTypeId, version, value => encode((T)value), value => decode(value)));
    }

    internal ParameterCodec RequirePropertyCodec(string id, string version)
    {
        // Command signatures disambiguate repeated names. Untyped properties need a unique wire ID.
        var matches = Shared.propertyCodecs[(id, version)];
        GameState.Require(matches.Count() == 1, $"Missing or ambiguous property codec '{id}' version '{version}'.");
        var codec = matches.Single();
        GameState.Require(codec.CanPersistProperty, $"Runtime dependency '{id}' must be transient.");
        return codec;
    }

    /// <summary>Exclude a process-local property from object snapshots and the persisted transaction log.</summary>
    public void RegisterTransientProperty(string key)
    {
        CheckSharedSetup();
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        if (GameItemProperties.IsReserved(key))
            throw new ArgumentException($"Cannot exclude standard property '{key}'.");
        transientProperties.Add(key);
    }

    internal bool IsTransientProperty(string key) => Shared.transientProperties.Contains(key);

    public void RegisterRule(RuleDefinition rule)
    {
        CheckSharedSetup();
        ArgumentNullException.ThrowIfNull(rule);
        ArgumentException.ThrowIfNullOrWhiteSpace(rule.Key);
        ArgumentNullException.ThrowIfNull(rule.DefaultJson);
        ArgumentNullException.ThrowIfNull(rule.OverrideJson);
        ArgumentNullException.ThrowIfNull(rule.Validate);
        foreach (var name in rule.Dependencies.Concat(rule.Allowed).Concat(rule.Projections).Concat(rule.Required.Keys))
            ArgumentException.ThrowIfNullOrWhiteSpace(name, rule.Key);
        foreach (var type in rule.Arguments)
            ArgumentNullException.ThrowIfNull(type, rule.Key);
        if (factories.ContainsKey(rule.Key) || rule.Key.EndsWith(".config", StringComparison.Ordinal) ||
            rule.Key.StartsWith("Orders.", StringComparison.Ordinal) || rule.Key.StartsWith("Commands.", StringComparison.Ordinal))
            throw new ArgumentException($"Duplicate or reserved rule '{rule.Key}'.");
        if (rule.Build is null && (rule.AllowEmpty || rule.Arguments.FirstOrDefault() != typeof(IGameItem) ||
            rule.Arguments.SkipWhile(t => t == typeof(IGameItem)).Contains(typeof(IGameItem))))
            throw new ArgumentException($"Rule '{rule.Key}' needs a non-empty macro with game objects before parameters.");
        foreach (var (operation, count) in rule.Required)
            ArgumentOutOfRangeException.ThrowIfNegativeOrZero(count, $"{rule.Key}: {operation}");
        rules.Add(rule.Key, rule);
        Register(rule.Key, rule.Create);
    }

    public void RegisterOrder(OrderDefinition order)
    {
        CheckSharedSetup();
        ArgumentNullException.ThrowIfNull(order);
        ArgumentException.ThrowIfNullOrWhiteSpace(order.Id);
        if (order.Id.Contains('.') || !orders.TryAdd(order.Id, order))
            throw new ArgumentException($"Duplicate or invalid order '{order.Id}'.");
        Register($"Orders.{order.Id}.Macro", order.CreateMacro);
        Register($"Orders.{order.Id}", order.CreateCommand);
    }

    private void CheckSharedSetup()
    {
        if (parent is not null || frozen)
            throw new InvalidOperationException("Register definitions while configuring the parent Scope.");
    }

    private bool IsRegistered(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out Factory? factory)
    {
        if (factories.TryGetValue(key, out factory))
            return true;
        if (registrations.TryGetValue(key, out var registration))
        {
            factory = registration.Factory;
            return true;
        }
        return Shared.factories.TryGetValue(key, out factory);
    }

    private void AddFactory(string key, Factory factory, string? version)
    {
        if (frozen)
            throw new InvalidOperationException("The shared Scope is immutable. Use BattleScopeParent.Update.");
        factories[key] = factory;
        if (configuring || version is not null)
        {
            localVersions[key] = version ?? "1";
            savedState = null;
        }
    }

    internal static BattleScope CreateShared(Action<BattleScope>? configure)
    {
        var scope = new BattleScope();
        scope.factories["Ioc.Register"] = (active, args) =>
            new ActionCommand(() => active.AddFactory((string)args[0], (Factory)args[1], (string?)args.ElementAtOrDefault(2)));
        scope.Register("Scopes.Current", (_, _) => Current);
        scope.Register("Scopes.Current.Set", (_, args) => new ActionCommand(() => Current = (BattleScope?)args[0]));
        scope.Register("TransactionManager", (active, _) => active.Transactions);

        GeneratedRegistrations.Register(scope);

        scope.Register("Commands.Macro", (active, args) =>
        {
            MacroCommand macro = args[0] is IGameItem single
                ? new MacroCommand(single, (Func<IGameItem, ICommand[]>)args[1], active.Transactions)
                : new MacroCommand((IReadOnlyList<IGameItem>)args[0], (Func<IReadOnlyList<IGameItem>, ICommand[]>)args[1], active.Transactions);
            active.AttachCommandDescriptor(macro, new CommandDescriptor(
                Guid.NewGuid(), "Commands.Macro", macro.Targets, Children: macro.ChildCommands));
            return macro;
        });

        scope.Register("MacroCommand", (active, args) =>
        {
            var rule = (string)args[^1];
            var operations = active.Resolve<string[]>($"{rule}.config");
            var itemCount = 0;
            while (itemCount < args.Length - 1 && args[itemCount] is IGameItem)
                itemCount++;
            var items = new IGameItem[itemCount];
            for (var i = 0; i < itemCount; i++)
                items[i] = (IGameItem)args[i];
            var extraCount = args.Length - 1 - itemCount;
            var macro = new MacroCommand(items, buffered =>
            {
                var commandArgs = new object?[buffered.Count + extraCount];
                for (var i = 0; i < buffered.Count; i++)
                    commandArgs[i] = buffered[i];
                for (var i = 0; i < extraCount; i++)
                    commandArgs[buffered.Count + i] = args[itemCount + i];
                return operations.Select(key =>
                {
                    if (active.Rules.TryGetValue(rule, out var definition) && definition.Projections.Contains(key))
                    {
                        active.TryGetSignature(key, out var signature);
                        return active.Resolve<ICommand>(key, commandArgs[..signature!.Arguments.Length]);
                    }
                    return active.Resolve<ICommand>(key, commandArgs);
                }).ToArray();
            }, active.Transactions);
            active.AttachCommandDescriptor(macro, new CommandDescriptor(
                Guid.NewGuid(), "Commands.Macro", macro.Targets, Children: macro.ChildCommands));
            return macro;
        });
        StandardRules.Register(scope);
        StandardOrders.Register(scope);
        configure?.Invoke(scope);
        foreach (var (key, signature) in scope.signatures)
            foreach (var rule in signature.CompatibleRules)
                if (!scope.rules.ContainsKey(rule))
                    throw new ArgumentException($"Operation '{key}' declares unknown rule '{rule}'.");
        foreach (var order in scope.orders.Values)
            order.ValidateRegistration(scope.rules);
        scope.propertyCodecs = scope.codecs.Values.ToLookup(codec => (codec.PropertyTypeId, codec.Version));
        scope.frozen = true;
        return scope;
    }
}
