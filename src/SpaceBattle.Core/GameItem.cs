namespace SpaceBattle.Core;

public interface IGameItem
{
    object GetValue(string key);
    void SetValue(string key, object value);
}

public sealed class GameItem : IGameItem
{
    private Dictionary<string, object> values = new(StringComparer.Ordinal);

    public object GetValue(string key) => values[key];

    public void SetValue(string key, object value) => values[key] = value;

    internal Dictionary<string, object> Capture() => new(values, StringComparer.Ordinal);

    internal void Restore(Dictionary<string, object> snapshot) => values = snapshot;
}

[AttributeUsage(AttributeTargets.Interface)]
internal sealed class GenerateAdapterAttribute : Attribute;

[AttributeUsage(AttributeTargets.Class)]
internal sealed class GenerateCommandAttribute : Attribute;

[AttributeUsage(AttributeTargets.Property)]
internal sealed class ComputedAttribute : Attribute;
