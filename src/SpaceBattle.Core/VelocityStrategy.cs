namespace SpaceBattle.Core;

internal sealed class VelocityStrategy : IPropertyStrategy
{
    public object Resolve(IGameItem item) => Calculate(item);

    internal static Vector2D Calculate(IGameItem item)
    {
        var direction = (double)item.GetValue("Direction");
        var speed = (double)item.GetValue("Speed");
        var (sin, cos) = Math.SinCos(direction);
        return new Vector2D(checked((int)Math.Round(cos * speed)), checked((int)Math.Round(sin * speed)));
    }
}
