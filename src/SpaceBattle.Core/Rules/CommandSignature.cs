using System.Collections.Immutable;

namespace SpaceBattle.Core;

internal sealed record CommandSignature(ImmutableArray<Type> Arguments,
    ImmutableArray<string> CompatibleRules, ImmutableArray<string> Dependencies)
{
    internal static void Check(string key, ImmutableArray<Type> types, object[] args)
    {
        if (types.Length != args.Length)
            throw new ArgumentException($"{key} expects {types.Length} arguments, received {args.Length}.");
        for (var i = 0; i < args.Length; i++)
            if (!types[i].IsInstanceOfType(args[i]))
                throw new ArgumentException($"{key} expects {types[i].Name} at argument {i}.");
    }

    internal object[] Restore(string key, IGameItem[] targets, Dictionary<string, object>? values,
        IReadOnlyDictionary<Type, ParameterCodec> codecs)
    {
        var args = new object[Arguments.Length];
        var item = 0;
        var parameter = 0;
        foreach (var type in Arguments)
        {
            if (type == typeof(IGameItem))
            {
                GameState.Require(item < targets.Length, $"Missing target for '{key}'.");
                args[item + parameter] = targets[item++];
                continue;
            }

            var codec = codecs.GetValueOrDefault(type);
            var name = codec?.Name ?? $"arg{parameter}";
            var value = values?.GetValueOrDefault(name);
            GameState.Require(value is not null, $"Missing parameter '{name}' for '{key}'.");
            var decoded = codec is null ? value : codec.Decode(value);
            GameState.Require(type.IsInstanceOfType(decoded), $"Invalid parameter '{name}' for '{key}'.");
            args[item + parameter++] = decoded;
        }
        GameState.Require(item == targets.Length && parameter == (values?.Count ?? 0), $"Unexpected arguments for '{key}'.");
        return args;
    }
}
