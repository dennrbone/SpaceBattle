namespace SpaceBattle.Core;

public interface IGameItem
{
    object GetValue(string key);
    void SetValue(string key, object value);
}

public sealed class GameItem : IGameItem
{
    private readonly Dictionary<string, object> values = new(StringComparer.Ordinal);

    public object GetValue(string key) => values[key];

    public void SetValue(string key, object value) => values[key] = value;
}

internal interface IPropertyStrategy
{
    object Resolve(IGameItem item);
}

[AttributeUsage(AttributeTargets.Interface)]
internal sealed class GenerateAdapterAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class GenerateCommandAttribute : Attribute;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class ComputedAttribute : Attribute;

[AttributeUsage(AttributeTargets.Assembly, AllowMultiple = true)]
internal sealed class DependencyAttribute(Type contract, string propertyName, Type strategy) : Attribute
{
    public Type Contract { get; } = contract;
    public string PropertyName { get; } = propertyName;
    public Type Strategy { get; } = strategy;
}
