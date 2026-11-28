namespace SpaceBattle.Core;

[GenerateAdapter]
public interface IRotatableObject
{
    double BaseDirection { get; }
    int DirectionStep { get; set; }
    double Direction { get; set; }
}

[GenerateCommand]
internal sealed class RotateClockwise(IRotatableObject target, RotationSettings settings) : ICommand
{
    public void Execute()
    {
        var nextStep = settings.AdvanceStep(target.DirectionStep, -1);
        target.DirectionStep = nextStep;
        target.Direction = settings.ComputeAngle(target.BaseDirection, nextStep);
    }
}

[GenerateCommand]
internal sealed class RotateCounterClockwise(IRotatableObject target, RotationSettings settings) : ICommand
{
    public void Execute()
    {
        var nextStep = settings.AdvanceStep(target.DirectionStep, 1);
        target.DirectionStep = nextStep;
        target.Direction = settings.ComputeAngle(target.BaseDirection, nextStep);
    }
}

public readonly record struct PendingRocket(int OwnerPlayerId, Vector2D Position, double Direction);

[GenerateAdapter]
public interface IArmedObject
{
    int PlayerId { get; }
    Vector2D Position { get; }
    double Direction { get; }
    PendingRocket PendingRocket { get; set; }
}

[GenerateCommand]
internal sealed class FireRocket(IArmedObject shooter) : ICommand
{
    public void Execute() =>
        shooter.PendingRocket = new PendingRocket(shooter.PlayerId, shooter.Position, shooter.Direction);
}

[GenerateAdapter]
public interface IRocketMagazine
{
    int Rockets { get; set; }
}

internal readonly record struct RocketAmmoCost(int Amount);

[GenerateCommand]
internal sealed class ConsumeRocket(IRocketMagazine target, RocketAmmoCost cost) : ICommand
{
    public void Execute()
    {
        var rockets = target.Rockets;
        if (rockets < cost.Amount)
            throw new InsufficientRocketsException();

        target.Rockets = rockets - cost.Amount;
    }
}

internal sealed class InsufficientRocketsException()
    : OrderRejectedException(OrderResult.InsufficientRockets, "The ship has no rockets remaining.");

internal sealed class InvalidRefuelAmountException()
    : OrderRejectedException(OrderResult.InvalidRefuelAmount, "The fuel transfer amount must be positive.");

internal sealed class RefuelDisabledException()
    : OrderRejectedException(OrderResult.RefuelDisabled, "Refueling is disabled in this battle.");

internal sealed class TankerUnavailableException()
    : OrderRejectedException(OrderResult.TankerUnavailable, "The requested tanker ship is unavailable.");
