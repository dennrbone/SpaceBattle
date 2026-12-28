using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpaceBattle.Core;

// Only exceptions from the registered callbacks may reflect temporary codec unavailability.
internal sealed class PropertyCodecException(string message, Exception cause) : Exception(message, cause);

public sealed record SerializedValue(string Type, JsonElement Data)
{
    private const string CodecPrefix = "codec:";
    private sealed record EncodedProperty(string Version, SerializedValue Value);

    // Command signatures supply the type of an argument. GameItem keys have no fixed signature,
    // so a custom value carries its portable codec ID and version alongside the encoded data.
    internal static SerializedValue FromProperty(BattleScope scope, string key, object value)
    {
        ParameterCodec? codec = null;
        try
        {
            ArgumentNullException.ThrowIfNull(value);
            if (!scope.Codecs.TryGetValue(value.GetType(), out codec))
                return FromObject(value);
            scope.RequirePropertyCodec(codec.PropertyTypeId, codec.Version);
            var data = FromObject(InvokeCodec(codec.Encode, value, "Encoding"));
            // Progress records bypass full snapshot validation. Check readability before appending.
            DecodeProperty(codec, data);
            var encoded = new EncodedProperty(codec.Version, data);
            return new(CodecPrefix + codec.PropertyTypeId, JsonSerializer.SerializeToElement(encoded, GameState.Json));
        }
        catch (Exception error)
        {
            var detail = codec is null ? "Check its type and codec registration." :
                $"Codec '{codec.PropertyTypeId}' version '{codec.Version}'.";
            throw new InvalidDataException($"Cannot save property '{key}'. {detail} {error.Message}", error);
        }
    }

    internal object ToProperty(BattleScope scope, string key)
    {
        GameState.Require(!scope.IsTransientProperty(key), $"Unexpected transient property '{key}'.");
        try
        {
            if (Type?.StartsWith(CodecPrefix, StringComparison.Ordinal) != true)
                return ToObject();
            var encoded = Data.Deserialize<EncodedProperty>(GameState.Json);
            GameState.Require(encoded?.Value is not null, "Missing encoded property value.");
            var codec = scope.RequirePropertyCodec(Type[CodecPrefix.Length..], encoded.Version);
            return DecodeProperty(codec, encoded.Value);
        }
        catch (Exception error)
        {
            throw new InvalidDataException($"Cannot restore property '{key}': {error.Message}", error);
        }
    }

    private static object DecodeProperty(ParameterCodec codec, SerializedValue data)
    {
        var decoded = InvokeCodec(codec.Decode, data.ToObject(), "Decoding");
        GameState.Require(decoded?.GetType() == codec.ValueType, $"Invalid result from codec '{codec.PropertyTypeId}'.");
        return decoded!;
    }

    private static object InvokeCodec(Func<object, object> operation, object value, string operationName)
    {
        try
        {
            return operation(value);
        }
        catch (Exception error)
        {
            // A custom exception message may contain the input value or credentials.
            throw new PropertyCodecException($"{operationName} failed ({error.GetType().Name}).", error);
        }
    }

    public static SerializedValue FromObject(object value)
    {
        ArgumentNullException.ThrowIfNull(value);
        return value switch
        {
            int number => new("int", JsonSerializer.SerializeToElement(number, GameState.Json)),
            long number => new("long", JsonSerializer.SerializeToElement(number, GameState.Json)),
            double number when double.IsFinite(number) => new("double", JsonSerializer.SerializeToElement(number, GameState.Json)),
            bool flag => new("bool", JsonSerializer.SerializeToElement(flag, GameState.Json)),
            string text => new("string", JsonSerializer.SerializeToElement(text, GameState.Json)),
            Vector2D vector => new("Vector2D", JsonSerializer.SerializeToElement(vector, GameState.Json)),
            PendingRocket rocket when double.IsFinite(rocket.Direction) =>
                new("PendingRocket", JsonSerializer.SerializeToElement(rocket, GameState.Json)),
            FuelTransferRequest request =>
                new("int", JsonSerializer.SerializeToElement(request.Amount, GameState.Json)),
            _ => throw new InvalidOperationException($"Value of type '{value.GetType().Name}' cannot be serialized.")
        };
    }

    public object ToObject()
    {
        GameState.Require(!string.IsNullOrEmpty(Type), "Missing serialized value type.");
        try
        {
            return Type switch
            {
                "int" when Data.ValueKind == JsonValueKind.Number => Data.GetInt32(),
                "long" when Data.ValueKind == JsonValueKind.Number => Data.GetInt64(),
                "double" when Data.ValueKind == JsonValueKind.Number => RequireFinite(Data.GetDouble()),
                "bool" when Data.ValueKind is JsonValueKind.True or JsonValueKind.False => Data.GetBoolean(),
                "string" when Data.ValueKind == JsonValueKind.String => Data.GetString()!,
                "Vector2D" when Data.ValueKind == JsonValueKind.Object =>
                    JsonSerializer.Deserialize<Vector2D>(Data, GameState.Json),
                "PendingRocket" when Data.ValueKind == JsonValueKind.Object =>
                    ValidateRocket(JsonSerializer.Deserialize<PendingRocket>(Data, GameState.Json)),
                _ => throw new InvalidDataException($"Unsupported or malformed serialized value of type '{Type}'.")
            };
        }
        catch (Exception error) when (error is JsonException or FormatException or InvalidOperationException)
        {
            throw new InvalidDataException($"Malformed serialized value of type '{Type}'.", error);
        }
    }

    private static double RequireFinite(double value)
    {
        GameState.Require(double.IsFinite(value), "Serialized floating-point value must be finite.");
        return value;
    }

    private static PendingRocket ValidateRocket(PendingRocket rocket)
    {
        GameState.Require(double.IsFinite(rocket.Direction), "Serialized rocket direction must be finite.");
        return rocket;
    }
}

public sealed record SerializedCommand(
    Guid Id,
    string FactoryKey,
    string[] ObjectIds,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Dictionary<string, SerializedValue>? Parameters = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid[]? Children = null);

public sealed record CommandQueueState(
    Guid[] Queue,
    SerializedCommand[] Commands);

internal sealed record CommandDescriptor(
    Guid Id,
    string FactoryKey,
    IGameItem[] Targets,
    Dictionary<string, object>? Parameters = null,
    ICommand[]? Children = null,
    BattleOrder? SourceOrder = null);

internal static class CommandGraphSerializer
{
    internal const int MaxGraphSize = 1024;
    internal const int MaxNestingDepth = 16;

    internal static CommandQueueState Serialize(Battle battle, IEnumerable<ICommand> queue)
    {
        var queueIds = new List<Guid>();
        var nodes = new List<SerializedCommand>();
        var emitted = new HashSet<Guid>();

        foreach (var command in queue)
            queueIds.Add(Emit(command, depth: 0));

        return new CommandQueueState(queueIds.ToArray(), nodes.ToArray());

        Guid Emit(ICommand command, int depth)
        {
            if (depth > MaxNestingDepth)
                throw new InvalidOperationException("Command nesting depth exceeds the serialization limit.");

            var descriptor = battle.GetCommandDescriptor(command);
            if (!emitted.Add(descriptor.Id))
                throw new InvalidOperationException("Duplicate command identifier detected.");
            if (nodes.Count >= MaxGraphSize)
                throw new InvalidOperationException("Command graph size exceeds the serialization limit.");

            Guid[]? children = null;
            if (descriptor.Children is { Length: > 0 } childCommands)
            {
                children = new Guid[childCommands.Length];
                for (var i = 0; i < childCommands.Length; i++)
                    children[i] = Emit(childCommands[i], depth + 1);
            }

            var objectIds = new string[descriptor.Targets.Length];
            for (var i = 0; i < descriptor.Targets.Length; i++)
            {
                var objectId = battle.Transactions.GetObjectId(descriptor.Targets[i]);
                if (!battle.HasGameItem(objectId))
                    throw new InvalidOperationException($"Game object '{objectId}' does not belong to this battle.");
                objectIds[i] = objectId;
            }

            Dictionary<string, SerializedValue>? parameters = null;
            if (descriptor.Parameters is { Count: > 0 } rawParameters)
            {
                parameters = new Dictionary<string, SerializedValue>(StringComparer.Ordinal);
                foreach (var (key, value) in rawParameters)
                    parameters[key] = SerializedValue.FromObject(value);
            }

            nodes.Add(new SerializedCommand(descriptor.Id, descriptor.FactoryKey, objectIds, parameters, children));
            return descriptor.Id;
        }
    }

    internal static List<ICommand> Deserialize(Battle battle, CommandQueueState state)
    {
        GameState.Require(state.Queue is not null && state.Commands is not null, "Incomplete command queue state.");
        GameState.Require(state.Queue!.Length <= MaxGraphSize && state.Commands!.Length <= MaxGraphSize,
            "Command graph size exceeds the limit.");

        var byId = new Dictionary<Guid, SerializedCommand>(state.Commands.Length);
        var parsedParams = new Dictionary<Guid, Dictionary<string, object>?>(state.Commands.Length);
        foreach (var node in state.Commands)
        {
            GameState.Require(node is not null && node.Id != Guid.Empty &&
                !string.IsNullOrWhiteSpace(node.FactoryKey) && node.ObjectIds is not null,
                "Invalid serialized command entry.");
            GameState.Require(byId.TryAdd(node!.Id, node), $"Duplicate command UUID '{node.Id}'.");
            foreach (var objectId in node.ObjectIds!)
                GameState.Require(!string.IsNullOrWhiteSpace(objectId) && battle.HasGameItem(objectId),
                    $"Game object '{objectId}' was not found.");

            Dictionary<string, object>? values = null;
            if (node.Parameters is { Count: > 0 })
            {
                values = new Dictionary<string, object>(StringComparer.Ordinal);
                foreach (var (key, serialized) in node.Parameters)
                {
                    GameState.Require(!string.IsNullOrWhiteSpace(key) && serialized is not null,
                        $"Invalid parameter '{key}' on command '{node.Id}'.");
                    values[key] = serialized!.ToObject();
                }
            }
            parsedParams[node.Id] = values;
        }

        var referenced = new HashSet<Guid>();
        var visiting = new HashSet<Guid>();
        foreach (var rootId in state.Queue)
            ValidateTree(rootId, depth: 0);

        GameState.Require(referenced.Count == byId.Count, "Command graph contains unreferenced commands.");

        var result = new List<ICommand>(state.Queue.Length);
        foreach (var rootId in state.Queue)
            result.Add(Reconstruct(battle, byId, parsedParams, rootId, parentBuffers: null));
        return result;

        void ValidateTree(Guid id, int depth)
        {
            SerializedCommand? node = null;
            GameState.Require(id != Guid.Empty && byId.TryGetValue(id, out node),
                $"Command reference '{id}' was not found.");
            GameState.Require(visiting.Add(id), $"Cyclic command dependency detected at '{id}'.");
            GameState.Require(depth <= MaxNestingDepth, "Command nesting depth exceeds the limit.");
            GameState.Require(referenced.Add(id), $"Duplicate command reference '{id}' in command graph.");

            if (node!.Children is { } children)
            {
                foreach (var childId in children)
                    ValidateTree(childId, depth + 1);
            }

            visiting.Remove(id);
        }
    }

    private static ICommand Reconstruct(
        Battle battle,
        Dictionary<Guid, SerializedCommand> byId,
        Dictionary<Guid, Dictionary<string, object>?> parsedParams,
        Guid id,
        IReadOnlyDictionary<string, IGameItem>? parentBuffers)
    {
        var node = byId[id];
        var parameters = parsedParams[id];
        var scope = battle.Scope;

        if (node.FactoryKey == "Commands.Macro")
        {
            GameState.Require(node.Children is { Length: > 0 } && node.ObjectIds.Length > 0 && parameters is null,
                $"Invalid macro command '{node.Id}'.");

            var items = ResolveItems(battle, node.ObjectIds, parentBuffers);
            var command = scope.Resolve<ICommand>("Commands.Macro", items,
                (Func<IReadOnlyList<IGameItem>, ICommand[]>)(buffers =>
                {
                    var childBuffers = parentBuffers is null
                        ? new Dictionary<string, IGameItem>(StringComparer.Ordinal)
                        : new Dictionary<string, IGameItem>(parentBuffers, StringComparer.Ordinal);
                    for (var i = 0; i < node.ObjectIds.Length; i++)
                        childBuffers[node.ObjectIds[i]] = buffers[i];

                    var children = new ICommand[node.Children!.Length];
                    for (var i = 0; i < node.Children.Length; i++)
                        children[i] = Reconstruct(battle, byId, parsedParams, node.Children[i], childBuffers);
                    return children;
                }));
            scope.UpdateCommandId(command, node.Id);
            return command;
        }

        if (node.FactoryKey.StartsWith("Orders.", StringComparison.Ordinal))
        {
            GameState.Require(parentBuffers is null, "Order commands cannot be nested inside macro commands.");
            var order = OrderParameters.Read(scope, node.FactoryKey, parameters);
            ICommand? childMacro = null;
            if (node.Children is { Length: > 0 })
            {
                GameState.Require(node.Children.Length == 1, $"Order command '{node.Id}' must have at most one child macro.");
                var definition = scope.Orders[order.Kind];
                var ship = battle.FindShip(order.ShipId);
                GameState.Require(ship is not null, $"Missing ship for '{node.FactoryKey}'.");
                var arguments = definition.Bind(new OrderContext(battle, order, ship));
                var bound = byId[node.Children[0]];
                GameState.Require(arguments is not null &&
                    node.ObjectIds.SequenceEqual(arguments.OfType<IGameItem>().Select(battle.Transactions.GetObjectId)) &&
                    node.ObjectIds.SequenceEqual(bound.ObjectIds) && !bound.FactoryKey.StartsWith("Orders.", StringComparison.Ordinal),
                    $"Order command '{node.Id}' object references do not match its parameters.");
                ValidateOrderOperations(battle, scope.Rules[definition.Rule], arguments, bound, byId, parsedParams);
                childMacro = Reconstruct(battle, byId, parsedParams, node.Children[0], parentBuffers: null);
            }
            else
            {
                GameState.Require(node.ObjectIds.Length == 0,
                    $"Unbound order command '{node.Id}' cannot declare object references.");
            }

            return battle.CreateOrderCommand(order, childMacro, node.Id);
        }

        GameState.Require(node.Children is null or { Length: 0 },
            $"Leaf command '{node.FactoryKey}' cannot declare child commands.");
        GameState.Require(node.FactoryKey.StartsWith("Commands.", StringComparison.Ordinal) && scope.HasRegistration(node.FactoryKey),
            $"Unknown command factory '{node.FactoryKey}'.");

        var resolvedItems = ResolveItems(battle, node.ObjectIds, parentBuffers);
        ICommand leaf;
        if (scope.TryGetSignature(node.FactoryKey, out var signature))
        {
            var args = signature.Restore(node.FactoryKey, resolvedItems, parameters, scope.Codecs);
            leaf = scope.Resolve<ICommand>(node.FactoryKey, args);
        }
        else
        {
            GameState.Require(resolvedItems.Length > 0, $"Command '{node.FactoryKey}' requires at least one game object.");
            var args = new List<object?>(resolvedItems.Length + (parameters?.Count ?? 0));
            foreach (var item in resolvedItems)
                args.Add(item);
            if (parameters is not null)
            {
                // Untyped legacy factories received named values in ordinal key order.
                var names = Enumerable.Range(0, parameters.Count).Select(ParameterCodec.PositionalName);
                if (!names.All(parameters.ContainsKey))
                    names = parameters.Keys.Order(StringComparer.Ordinal);
                foreach (var name in names)
                    args.Add(parameters[name]);
            }
            leaf = scope.Resolve<ICommand>(node.FactoryKey, args.ToArray());
        }

        scope.UpdateCommandId(leaf, node.Id);
        return leaf;
    }

    private static void ValidateOrderOperations(Battle battle, RuleDefinition rule, object[] arguments,
        SerializedCommand bound, Dictionary<Guid, SerializedCommand> byId,
        Dictionary<Guid, Dictionary<string, object>?> parameters)
    {
        // A queued macro can predate the current JSON. Check its own composition against the contract.
        GameState.Require(arguments.Length == rule.Arguments.Length, $"Invalid argument count for '{rule.Key}'.");
        var operations = new List<SerializedCommand>();
        CollectOperations(bound);
        var scope = battle.Scope;
        try
        {
            RuleLoader.Validate(scope, rule, battle.Config, operations.Select(op => op.FactoryKey).ToArray());
        }
        catch (FormatException error)
        {
            throw new InvalidDataException(error.Message, error);
        }

        foreach (var operation in operations)
        {
            scope.TryGetSignature(operation.FactoryKey, out var signature);
            var expected = arguments.Take(signature!.Arguments.Length);
            GameState.Require(operation.ObjectIds.SequenceEqual(expected.OfType<IGameItem>().Select(battle.Transactions.GetObjectId)),
                $"Arguments of '{operation.FactoryKey}' do not match the order for '{rule.Key}'.");
            var used = new HashSet<string>(StringComparer.Ordinal);
            for (var i = 0; i < signature.Arguments.Length; i++)
            {
                var type = signature.Arguments[i];
                if (type == typeof(IGameItem))
                    continue;
                var (name, value) = ParameterCodec.Write(scope.Codecs, type, arguments[i], used);
                GameState.Require(Equals(parameters[operation.Id]?.GetValueOrDefault(name), value),
                    $"Parameter '{name}' does not match the order for '{rule.Key}'.");
            }
        }

        void CollectOperations(SerializedCommand command)
        {
            if (command.FactoryKey != "Commands.Macro")
                operations.Add(command);
            else
                foreach (var id in command.Children ?? [])
                    CollectOperations(byId[id]);
        }
    }

    private static IGameItem[] ResolveItems(
        Battle battle,
        string[] objectIds,
        IReadOnlyDictionary<string, IGameItem>? parentBuffers)
    {
        var items = new IGameItem[objectIds.Length];
        for (var i = 0; i < objectIds.Length; i++)
        {
            items[i] = parentBuffers is not null && parentBuffers.TryGetValue(objectIds[i], out var buffered)
                ? buffered
                : battle.GetGameItem(objectIds[i]);
        }
        return items;
    }

}
