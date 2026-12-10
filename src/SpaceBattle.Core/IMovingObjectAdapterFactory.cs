namespace SpaceBattle.Core;

public interface IMovingObjectAdapterFactory
{
    IMovingObject Create(IGameItem item);
}
