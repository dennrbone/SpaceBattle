namespace SpaceBattle.Core;

/// <summary>Maps a command argument or object property to a portable value.</summary>
internal sealed record ParameterCodec(Type ValueType, string Name, string PropertyTypeId, string Version,
    Func<object, object> Encode, Func<object, object> Decode)
{
    // A command parameter registration must not opt process-local services into object snapshots.
    private static readonly Type[] RuntimeTypes =
    [
        typeof(ICommand), typeof(IGameItem), typeof(Delegate), typeof(BattleScope),
        typeof(BattleScopeParent), typeof(GameTransactionManager), typeof(Thread), typeof(Task),
        typeof(Lock), typeof(WaitHandle), typeof(SemaphoreSlim), typeof(ReaderWriterLockSlim),
        typeof(Stream)
    ];

    internal bool CanPersistProperty { get; } =
        ValueType != typeof(object) && !RuntimeTypes.Any(t => t.IsAssignableFrom(ValueType)) &&
        !ValueType.GetInterfaces().Any(contract => contract.IsDefined(typeof(GenerateAdapterAttribute), false) ||
            contract.GetMethods().Any(method => method.ReturnType.IsDefined(typeof(GenerateAdapterAttribute), false)));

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
