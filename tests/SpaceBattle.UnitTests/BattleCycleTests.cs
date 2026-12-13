using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed class BattleCycleTests
{
    [Fact]
    public void TimedOutCycleUsesOpenStepAndExecutesLateOrdersWithoutAnEleventhTick()
    {
        var battle = new Battle(50, 50);
        battle.AddShip(10, 1, new(1, 1), new(1, 0), 0);
        battle.AddShip(20, 2, new(40, 40), new(-1, 0), 0);
        for (var step = 0; step < 100; step++)
            battle.AdvanceStep();

        var cycle = new BattleCycle(battle);
        Assert.True(cycle.IsReady);
        cycle.Open(battle.Step);
        Assert.Equal(ReplyReceipt.NotPublished, cycle.CheckStep(101));
        Assert.Equal(ReplyReceipt.UnknownGeneration, cycle.CheckStep(99));
        cycle.RecordReply(1);
        cycle.Execute([[BattleOrder.Move(1, 10)]], advance: true);
        cycle.FinishQuantum(advanced: true, close: false);
        Assert.Equal(new Vector2D(2, 1), battle.GetSnapshot().Ships[0].Position);

        for (var step = 101; step < 110; step++)
        {
            Assert.True(cycle.IsReady);
            cycle.Execute([], advance: true);
            cycle.FinishQuantum(advanced: true, close: false);
        }

        Assert.Equal(110, battle.Step);
        Assert.Equal(0, cycle.RemainingTicks);
        Assert.False(cycle.IsReady);
        Assert.Equal(ReplyReceipt.Accepted, cycle.CheckStep(100));
        cycle.RecordReply(2);
        Assert.True(cycle.IsReady);
        cycle.Execute([[BattleOrder.Move(2, 20)]], advance: false);
        cycle.FinishQuantum(advanced: false, close: true);

        Assert.Equal(110, battle.Step);
        Assert.Equal(new Vector2D(39, 40), battle.GetSnapshot().Ships[1].Position);
        cycle.Open(battle.Step);
        Assert.Equal(ReplyReceipt.ClosedGeneration, cycle.CheckStep(100));
        Assert.Equal(ReplyReceipt.UnknownGeneration, cycle.CheckStep(101));
        Assert.False(cycle.HasReplied(1));
    }
}
