using System.Collections.Generic;
using System.Linq;
using SpaceBattle.Core;

public sealed class AssaultAgent : IPlayerProgram
{
    public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
    {
        var fleet = snapshot.Ships.Where(ship => ship.PlayerId == playerId && ship.IsActive);
        return snapshot.Step switch
        {
            12 or 16 or 19 or 24 => fleet.Select(ship => BattleOrder.Move(playerId, ship.ShipId)).ToArray(),
            15 or 17 or 18 or 21 => fleet.Select(ship => BattleOrder.RotateClockwise(playerId, ship.ShipId)).ToArray(),
            32 => fleet.Select(ship => BattleOrder.Fire(playerId, ship.ShipId)).ToArray(),
            _ => []
        };
    }
}
