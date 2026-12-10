namespace SpaceBattle.Core;

[GenerateAdapter]
public interface IRotatableObject
{
    double BaseDirection { get; }
    int DirectionStep { get; set; }
    double Direction { get; set; }
}
