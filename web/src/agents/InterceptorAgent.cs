using System.Collections.Generic;
using System.Linq;
using SpaceBattle.Core;

public sealed class InterceptorAgent : IPlayerProgram
{
    public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
    {
        var fleet = snapshot.Ships.Where(ship => ship.PlayerId == playerId && ship.IsActive);
        return snapshot.Step switch
        {
            6 or 9 or 12 or 14 or 17 or 19 => fleet.Select(ship => BattleOrder.Move(playerId, ship.ShipId)).ToArray(),
            8 or 10 or 11 or 13 or 22 => fleet.Select(ship => BattleOrder.RotateClockwise(playerId, ship.ShipId)).ToArray(),
            23 or 28 => fleet.Select(ship => BattleOrder.Fire(playerId, ship.ShipId)).ToArray(),
            _ => []
        };
    }
}
