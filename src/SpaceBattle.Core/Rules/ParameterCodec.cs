namespace SpaceBattle.Core;

/// <summary>Maps a command argument to a named portable value in a queue snapshot.</summary>
internal sealed record ParameterCodec(string Name, Func<object, object> Encode, Func<object, object> Decode)
{
    internal static string PositionalName(int index) => $"arg{index}";

    // Walk parameters in signature order, excluding game objects. Preserve every unambiguous legacy key.
    internal static (string Name, ParameterCodec? Codec) Bind(IReadOnlyDictionary<Type, ParameterCodec> codecs,
        Type type, HashSet<string> used)
    {
        var codec = codecs.GetValueOrDefault(type);
        var name = codec?.Name ?? PositionalName(used.Count);
        if (!used.Add(name))
        {
            name = $"{name}#{used.Count}";
            while (!used.Add(name))
                name += "#";
        }
        return (name, codec);
    }

    internal static (string Name, object Value) Write(IReadOnlyDictionary<Type, ParameterCodec> codecs,
        Type type, object argument, HashSet<string> used)
    {
        var (name, codec) = Bind(codecs, type, used);
        return (name, codec is null ? argument : codec.Encode(argument));
    }
}
