namespace SpaceBattle.Core;

/// <summary>Maps a command argument to a named portable value in a queue snapshot.</summary>
internal sealed record ParameterCodec(string Name, Func<object, object> Encode, Func<object, object> Decode)
{
    internal static (string Name, object Value) Write(IReadOnlyDictionary<Type, ParameterCodec> codecs, object argument, int index) =>
        codecs.TryGetValue(argument.GetType(), out var codec)
            ? (codec.Name, codec.Encode(argument)) : ($"arg{index}", argument);
}
