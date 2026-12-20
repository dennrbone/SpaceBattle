namespace SpaceBattle.Core;

public sealed class GameItem(string? id = null) : IGameItem
{
    private readonly Dictionary<string, object> values = new(StringComparer.Ordinal);

    public string? Id { get; } = id;

    public object GetValue(string key) => values[key];

    internal bool TryGetValue(string key, out object? value) => values.TryGetValue(key, out value);

    public void SetValue(string key, object value) => values[key] = value;

    internal void RemoveValue(string key) => values.Remove(key);
}

[AttributeUsage(AttributeTargets.Interface)]
internal sealed class GenerateAdapterAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class GenerateCommandAttribute : Attribute;

[AttributeUsage(AttributeTargets.Parameter)]
internal sealed class CommandParameterAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class, AllowMultiple = true)]
internal sealed class CompatibleRuleAttribute(string ruleName) : Attribute
{
    public string RuleName { get; } = ruleName;
}

[AttributeUsage(AttributeTargets.Property)]
internal sealed class ComputedAttribute : Attribute;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class DependencyAttribute(Type contract, string propertyName, Type strategy) : Attribute
{
    public Type Contract { get; } = contract;
    public string PropertyName { get; } = propertyName;
    public Type Strategy { get; } = strategy;
}
