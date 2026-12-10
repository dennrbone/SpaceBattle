namespace SpaceBattle.Core;

[GenerateAdapter]
public interface IMovingObject
{
    Vector2D Position { get; set; }

    [Computed]
    Vector2D Velocity { get; }
}
