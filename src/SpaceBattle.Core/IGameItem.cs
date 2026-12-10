namespace SpaceBattle.Core;

public interface IGameItem
{
    object GetValue(string key);
    void SetValue(string key, object value);
}
