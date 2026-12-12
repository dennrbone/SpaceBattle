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

internal readonly record struct RotationSettings(int DirectionCount, double StepRadians)
{
    public static RotationSettings FromStep(double stepRadians) =>
        new(Math.Max(2, (int)Math.Round(2 * Math.PI / stepRadians)), stepRadians);

    public int AdvanceStep(int currentStep, int delta) =>
        ((currentStep + delta) % DirectionCount + DirectionCount) % DirectionCount;

    public double ComputeAngle(double baseDirection, int step)
    {
        if (step == 0)
            return baseDirection;

        var signedStep = step * 2 > DirectionCount ? step - DirectionCount : step;
        return baseDirection + signedStep * StepRadians;
    }
}
