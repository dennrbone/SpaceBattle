using System.Collections.Generic;
using System.Linq;
using SpaceBattle.Core;

public sealed class PatrolAgent : IPlayerProgram
{
    public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
    {
        var fleet = snapshot.Ships.Where(ship => ship.PlayerId == playerId && ship.IsActive);
        return snapshot.Step switch
        {
            10 or 13 or 17 or 20 => fleet.Select(ship => BattleOrder.Move(playerId, ship.ShipId)).ToArray(),
            12 or 15 or 16 or 18 or 22 => fleet.Select(ship => BattleOrder.RotateClockwise(playerId, ship.ShipId)).ToArray(),
            25 or 29 => fleet.Select(ship => BattleOrder.Fire(playerId, ship.ShipId)).ToArray(),
            _ => []
        };
    }
}
