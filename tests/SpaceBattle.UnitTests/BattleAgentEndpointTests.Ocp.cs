using System.Net.WebSockets;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleAgentEndpointTests
{
    [Fact]
    public async Task ParameterizedOrderWaitsForAdmissionAndReplaysOnlyWithTheSameParameters()
    {
        var parent = new BattleScopeParent("numbered/1", scope => scope.RegisterOrder(new("NumberedMove", "Movement")
        {
            Accepts = order => order.Parameters is "1" or "2"
        }));
        Start(new Battle(parent, OcpOrderTests.Settings.WithRulesJson("""{"Movement":["Commands.Move"]}""")));
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        scheduler.Receiver.UseDurableAdmission(async (battle, player, step, message, orders) =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(Token);
            var result = scheduler.Receiver.Receive(battle, player, step, message, orders, out var expected);
            return (result, expected);
        });
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        await a.Snapshot(0);
        await b.Snapshot(0);
        var id = Guid.NewGuid();
        object[] orders = [new { shipId = 10, kind = "NumberedMove", parameters = 1 }];
        await a.Reply(0, id, orders);
        await started.Task.WaitAsync(Token);
        var receipt = a.Receipt(0, id, "accepted");
        Assert.False(receipt.IsCompleted);
        release.SetResult();
        await receipt;
        await a.Reply(0, id, [new { shipId = 10, kind = "numberedMove", parameters = 1 }]);
        await a.Receipt(0, id, "accepted");
        await a.Reply(0, id, []);
        await a.Receipt(0, id, "rejected", ReplyReceipt.MessageIdConflict);
        await a.Reply(0, id, [new { shipId = 10, kind = "Move", parameters = 1 }]);
        await a.Receipt(0, id, "rejected", ReplyReceipt.MessageIdConflict);
        await a.Reply(0, id, [new { shipId = 10, kind = "NumberedMove", parameters = 2 }]);
        await a.Receipt(0, id, "rejected", ReplyReceipt.MessageIdConflict);
        await SendUntilAccepted(b, 0, []);
        Assert.Equal(new Vector2D(3, 1), (await a.Snapshot()).Ships[0].Position);
    }

    [Fact]
    public async Task RepeatedMoveNotificationsCloseTheConnectionAfterOneRedirect()
    {
        Start(new Battle(OcpOrderTests.Extensions(), OcpOrderTests.Settings));
        sendGate = new SendGate(message => message.TryGetProperty("snapshot", out _));
        using var a = await Connect(alice, holdSend: true);
        await sendGate.Entered.WaitAsync(Token);
        var target = new Uri("ws://localhost:5002/ws/battles/1");
        snapshots.NotifyMoved(1, 1, 2, target);
        snapshots.NotifyMoved(1, 1, 2, target);
        snapshots.NotifyMoved(1, 1, 2, target);
        sendGate.Release();
        await a.Snapshot(0);
        await a.Redirect(target);
        await a.ExpectClose(WebSocketCloseStatus.EndpointUnavailable);
    }

    [Fact]
    public async Task DoubleMoveIsAdmittedOnlyForTheConfiguredBattleAndExecutesAfterWorkerTransfer()
    {
        var game = Start(new Battle(OcpOrderTests.Extensions(), OcpOrderTests.Settings), worker: 0);
        Start(CreateBattle(), id: 2);
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        using var vanilla = await Connect(alice, 2);
        await a.Snapshot(0);
        await b.Snapshot(0);
        await vanilla.Snapshot(0);
        object[] orders = [new AgentOrder(10, "DoubleMove")];
        await Reject(vanilla, 0, ReplyReceipt.InvalidOrder, orders: orders);
        foreach (var kind in new[] { "Ioc.Register", "Orders.Move.Macro", "Commands.Move", "TransactionManager", "0" })
            await Reject(a, 0, ReplyReceipt.InvalidOrder, orders: [new AgentOrder(10, kind)]);
        await Reject(a, 0, ReplyReceipt.InvalidOrder, orders: [new AgentOrder(10, "DoubleMove", TransferAmount: 5)]);
        await Reject(a, 0, ReplyReceipt.InvalidOrder, orders: [new AgentOrder(10, "DoubleMove", TankerShipId: 20)]);
        await Reject(a, 0, ReplyReceipt.InvalidOrder, orders: [new { shipId = 10, kind = "DoubleMove", parameters = true }]);
        Assert.True(await game.MoveToAsync(1).WaitAsync(Token));
        var id = await SendUntilAccepted(a, 0, orders);
        await a.Reply(0, id, orders);
        await a.Receipt(0, id, "accepted");
        await SendUntilAccepted(b, 0, [new AgentOrder(20, "rotateClockwise")]);
        var snapshot = await a.Snapshot();
        Assert.Equal(new Vector2D(4, 1), snapshot.Ships[0].Position);
        Assert.Equal(4, snapshot.Ships[0].Fuel);
        Assert.Equal(-Math.PI / 2, snapshot.Ships[1].Direction);
    }
}
