using System.Collections.Immutable;
using System.Diagnostics.CodeAnalysis;
using System.Runtime.CompilerServices;
using System.Text.Json;

namespace SpaceBattle.Core;

public sealed class BattleScope
{
    public delegate object? Factory(BattleScope scope, object[] args);

    private const string BuiltInVersion = "1";
    private static readonly ThreadLocal<BattleScope?> current = new();
    private static readonly BattleScope shared = CreateShared();
    private readonly Dictionary<string, Factory> factories = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> localVersions = new(StringComparer.Ordinal);
    private readonly ConditionalWeakTable<ICommand, CommandDescriptor> commandDescriptors = new();
    private readonly BattleScopeParent parent = BattleScopeParent.Default;
    private ImmutableDictionary<string, ScopeRegistration> observed = ImmutableDictionary<string, ScopeRegistration>.Empty;
    private ImmutableDictionary<string, ScopeRegistration> registrations = ImmutableDictionary<string, ScopeRegistration>.Empty;
    private BattleScopeState? savedState;
    private bool configuring;

    private BattleScope()
    {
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
        BattleScopeParent? scopeParent = null, BattleScopeState? restored = null, bool restoring = false)
    {
        Transactions = new GameTransactionManager(config.MaxTransactionLogEntries);
        parent = scopeParent ?? BattleScopeParent.Default;
        if (restoring)
        {
            GameState.Require(restored is null || restored.BuiltInVersion == BuiltInVersion, "Unsupported built-in Scope version.");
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

        var movementJson = config.MovementJson
            ?? GetRuleJson(config, "Movement")
            ?? ReadDefaultMovement(config.MovementFuelCost.HasValue);
        var fireJson = GetRuleJson(config, "Fire")
            ?? (config.RocketAmmoCost.HasValue
                ? """["Commands.ConsumeRocket", "Commands.FireRocket"]"""
                : """["Commands.FireRocket"]""");
        var rotateCwJson = GetRuleJson(config, "RotateClockwise") ?? """["Commands.RotateClockwise"]""";
        var rotateCcwJson = GetRuleJson(config, "RotateCounterClockwise") ?? """["Commands.RotateCounterClockwise"]""";
        var straightMoveJson = GetRuleJson(config, "StraightMove") ?? """["Commands.Move"]""";
        var refuelJson = GetRuleJson(config, "Refuel") ?? """["Commands.TransferFuel"]""";

        configuring = true;
        configure?.Invoke(this);
        configuring = false;
        var movementOperations = LoadRuleOperations("Movement", movementJson, "Commands.", "Commands.Move", requireCompatibility: true);
        var fireOperations = LoadRuleOperations("Fire", fireJson, "Commands.", "Commands.FireRocket");
        var rotateCwOperations = LoadRuleOperations("RotateClockwise", rotateCwJson, "Commands.", "Commands.RotateClockwise");
        var rotateCcwOperations = LoadRuleOperations("RotateCounterClockwise", rotateCcwJson, "Commands.", "Commands.RotateCounterClockwise");
        var straightMoveOperations = LoadRuleOperations("StraightMove", straightMoveJson, "Commands.", "Commands.Move");
        var refuelOperations = LoadRuleOperations("Refuel", refuelJson, "Commands.", "Commands.TransferFuel");

        Register("Movement.config", (_, _) => movementOperations);
        Register("Fire.config", (_, _) => fireOperations);
        Register("RotateClockwise.config", (_, _) => rotateCwOperations);
        Register("RotateCounterClockwise.config", (_, _) => rotateCcwOperations);
        Register("StraightMove.config", (_, _) => straightMoveOperations);
        Register("Refuel.config", (_, _) => refuelOperations);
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
        var paramIndex = 0;
        foreach (var arg in args)
        {
            if (arg is IGameItem item)
                targets.Add(BufferedGameItem.Unwrap(item));
            else if (arg is FuelTransferRequest request)
                (parameters ??= new Dictionary<string, object>(StringComparer.Ordinal))["transferAmount"] = request.Amount;
            else if (arg is not null)
                (parameters ??= new Dictionary<string, object>(StringComparer.Ordinal))[$"arg{paramIndex++}"] = arg;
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
        BuiltInVersion,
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

    internal void RegisterCommand(string key, Factory factory, string[] compatibleRules, string[] dependencies)
    {
        Register(key, factory);
        foreach (var rule in compatibleRules)
            Register($"RuleOperations.{rule}.{key}", (_, _) => true);
        Register($"CommandDependencies.{key}", (_, _) => dependencies);
    }

    internal void LoadCollisionRule(BattleConfig config)
    {
        var defaultKey = config.ShipCollisionRuleKey
            ?? (config.ShipCollisionBehavior == ShipCollisionBehavior.Bounce
                ? "Collisions.Ship.Bounce"
                : "Collisions.Ship.Destroy");
        var collisionJson = GetRuleJson(config, "Collisions.Ship")
            ?? JsonSerializer.Serialize(new[] { defaultKey });
        var operations = LoadRuleOperations("Collisions.Ship", collisionJson, "Collisions.Ship.", null);
        Register("Collisions.Ship.config", (_, _) => operations);
        Register("Collisions.Ship", (active, args) => new ActionCommand(() =>
        {
            foreach (var key in active.Resolve<string[]>("Collisions.Ship.config"))
                active.Resolve<ICommand>(key, args).Execute();
        }));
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
        return shared.factories.TryGetValue(key, out factory);
    }

    private void AddFactory(string key, Factory factory, string? version)
    {
        factories[key] = factory;
        if (configuring || version is not null)
        {
            localVersions[key] = version ?? "1";
            savedState = null;
        }
    }

    private static BattleScope CreateShared()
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
                return operations.Select(key => active.Resolve<ICommand>(key, commandArgs)).ToArray();
            }, active.Transactions);
            active.AttachCommandDescriptor(macro, new CommandDescriptor(
                Guid.NewGuid(), "Commands.Macro", macro.Targets, Children: macro.ChildCommands));
            return macro;
        });
        scope.Register("Movement", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "Movement"));
        scope.Register("StraightMove", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "StraightMove"));
        scope.Register("RotateClockwise", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "RotateClockwise"));
        scope.Register("RotateCounterClockwise", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "RotateCounterClockwise"));
        scope.Register("Fire", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], "Fire"));
        scope.Register("Refuel", (active, args) => active.Resolve<ICommand>("MacroCommand", args[0], args[1], args[2], "Refuel"));
        return scope;
    }

    private static string? GetRuleJson(BattleConfig config, string ruleName) =>
        config.RuleConfigs is not null && config.RuleConfigs.TryGetValue(ruleName, out var json) ? json : null;

    private static string ReadDefaultMovement(bool withFuel)
    {
        var name = withFuel ? "MovementWithFuel" : "Movement";
        using var stream = typeof(BattleScope).Assembly.GetManifestResourceStream($"SpaceBattle.Core.Rules.{name}.json")!;
        using var reader = new StreamReader(stream);
        return reader.ReadToEnd();
    }

    private string[] LoadRuleOperations(
        string ruleName,
        string json,
        string requiredPrefix,
        string? requiredCommand,
        bool requireCompatibility = false)
    {
        string[] operations;
        try
        {
            operations = JsonSerializer.Deserialize<string[]>(json) ?? [];
        }
        catch (JsonException error)
        {
            throw new FormatException($"{ruleName} must be a JSON array of operation keys. {error.Message}", error);
        }

        foreach (var key in operations)
        {
            if (key is null || !key.StartsWith(requiredPrefix, StringComparison.Ordinal) || !IsRegistered(key, out _))
                throw new FormatException($"{ruleName} contains unknown operation '{key ?? "null"}'.");

            if (requireCompatibility && !IsRegistered($"RuleOperations.{ruleName}.{key}", out _))
                throw new FormatException($"{ruleName} does not allow operation '{key}'.");
        }

        if (requiredCommand is not null)
        {
            if (operations.Count(key => key == requiredCommand) != 1)
                throw new FormatException($"{ruleName} must contain exactly one '{requiredCommand}' operation.");
        }
        else if (operations.Length == 0)
        {
            throw new FormatException($"{ruleName} must contain at least one operation.");
        }

        foreach (var key in operations)
        {
            var dependenciesKey = $"CommandDependencies.{key}";
            if (!IsRegistered(dependenciesKey, out _))
                continue;

            foreach (var dependency in Resolve<string[]>(dependenciesKey))
            {
                if (!IsRegistered(dependency, out _))
                    throw new FormatException($"{ruleName} operation '{key}' requires dependency '{dependency}'.");
            }
        }

        return operations;
    }
}
