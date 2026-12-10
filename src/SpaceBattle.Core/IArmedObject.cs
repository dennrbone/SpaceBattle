namespace SpaceBattle.Core;

[GenerateAdapter]
public interface IArmedObject
{
    int PlayerId { get; }
    Vector2D Position { get; }
    double Direction { get; }
    PendingRocket PendingRocket { get; set; }
}
