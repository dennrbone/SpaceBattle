using System.Collections.Generic;
using System.Linq;
using SpaceBattle.Core;

public sealed class EnduranceAgent : IPlayerProgram
{
    public IReadOnlyList<BattleOrder> DecideOrders(int playerId, BattleSnapshot snapshot)
    {
        if (snapshot.Step < 4)
            return [];

        var fleet = snapshot.Ships.Where(ship => ship.PlayerId == playerId && ship.IsActive).ToArray();
        var fighter = fleet.FirstOrDefault(ship => !ship.IsTanker);
        var tanker = fleet.FirstOrDefault(ship => ship.IsTanker);
        if (fighter is null)
            return [];

        // Move out and back, then circle four cells. Each move costs one fuel unit in the League.
        var move = BattleOrder.Move(playerId, fighter.ShipId);
        if (snapshot.Step <= 34)
        {
            var turn = BattleOrder.RotateClockwise(playerId, fighter.ShipId);
            var orders = new List<BattleOrder>();
            if (snapshot.Step > 4)
                orders.Add(turn);
            if (snapshot.Step is 5 or 6)
                orders.Add(turn);
            orders.Add(move);

            if (tanker is not null)
            {
                if (snapshot.Step is 8 or 13 or 14 or 19)
                    orders.Add(BattleOrder.RotateClockwise(playerId, tanker.ShipId));
                if (snapshot.Step is 10 or 17)
                    orders.Add(BattleOrder.Move(playerId, tanker.ShipId));
            }

            return orders;
        }

        // The last attempted move was refused at zero fuel. Refuel before the final advance.
        if (snapshot.Step == 35 && tanker is not null && fighter.Fuel == 0)
            return
            [
                BattleOrder.Refuel(playerId, fighter.ShipId, tanker.ShipId, 3),
                BattleOrder.Fire(playerId, tanker.ShipId)
            ];

        if (snapshot.Step == 36 && fighter.Fuel > 0)
            return [move, BattleOrder.Fire(playerId, fighter.ShipId)];

        return [];
    }
}
