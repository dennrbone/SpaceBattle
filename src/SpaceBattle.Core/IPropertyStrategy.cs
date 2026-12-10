namespace SpaceBattle.Core;

internal interface IPropertyStrategy
{
    object Resolve(IGameItem item);
}
