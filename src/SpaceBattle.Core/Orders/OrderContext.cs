namespace SpaceBattle.Core;

public readonly struct OrderContext
{
    internal OrderContext(Battle battle, BattleOrder order, Ship ship) =>
        (Battle, Order, Ship) = (battle, order, ship);

    internal Battle Battle { get; }
    public BattleOrder Order { get; }
    public Ship Ship { get; }
    public BattleScope Scope => Battle.Scope;
    public BattleConfig Config => Battle.Config;
    public Ship? FindShip(int id) => Battle.FindShip(id);
    public IGameItem ItemOf(Ship ship) => ship.Item;
    public void Record(BattleEvent entry) => Battle.RecordEvent(entry);
}
