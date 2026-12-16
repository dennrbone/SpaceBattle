using System.Net;
using System.Net.WebSockets;
using System.Text.Json;
using SpaceBattle.Core;
using SpaceBattle.WebSockets;
using static SpaceBattle.UnitTests.AgentWebSocketHost;

namespace SpaceBattle.UnitTests;

public class AgentWebSocketTests
{
    private static object Empty(Guid id, int step = 100, int battle = 7) =>
        new { BattleId = battle, ReplyToStep = step, MessageId = id, Orders = Array.Empty<object>() };

    [Fact]
    public async Task PushesToBothAgentsAndBindsFragmentedOrdersToSession()
    {
        await using var host = await Start();
        using var alice = await host.Connect();
        using var bob = await host.Connect("bob");
        await host.AssertSnapshot(alice);
        await host.AssertSnapshot(bob);
        var id = Guid.NewGuid();
        var data = JsonSerializer.SerializeToUtf8Bytes(new
        {
            BattleId = 7, ReplyToStep = 100, MessageId = id, PlayerId = 2,
            Orders = new object[]
            {
                new { Kind = "Move", ShipId = 11, PlayerId = 2 },
                new { Kind = "RotateClockwise", ShipId = 11 },
                new { Kind = "RotateCounterClockwise", ShipId = 11 },
                new { Kind = "Fire", ShipId = 11 },
                new { Kind = "Refuel", ShipId = 11, TankerShipId = 12, TransferAmount = 3 }
            }
        });
        await alice.SendAsync(data.AsMemory(0, 20), WebSocketMessageType.Text, false, host.Token);
        await alice.SendAsync(data.AsMemory(20), WebSocketMessageType.Text, true, host.Token);
        await host.AssertReceipt(alice, id, "Accepted");
        var packet = Assert.Single(host.Receiver.Queue);
        Assert.Equal((7, 1, 100, id), (packet.BattleId, packet.PlayerId, packet.Step, packet.Id));
        Assert.Equal(new[]
        {
            BattleOrder.Move(1, 11), BattleOrder.RotateClockwise(1, 11),
            BattleOrder.RotateCounterClockwise(1, 11), BattleOrder.Fire(1, 11), BattleOrder.Refuel(1, 11, 12, 3)
        }, packet.Orders);

        await host.Send(bob, Empty(id));
        await host.AssertReceipt(bob, id, "Accepted");
        var second = host.Receiver.Queue.Last();
        Assert.Equal(2, second.PlayerId);
        Assert.Empty(second.Orders);

        host.Snapshots.Publish(7, 1, 2, Field(110));
        await host.AssertSnapshot(alice, 110);
        await host.AssertSnapshot(bob, 110);
        await bob.CloseAsync(WebSocketCloseStatus.NormalClosure, null, host.Token);
        host.Snapshots.Publish(7, 1, 2, Field(112));
        await host.AssertSnapshot(alice, 112);
        using var reconnect = await host.Connect("bob");
        await host.AssertSnapshot(reconnect, 112);
    }

    [Fact]
    public async Task ReconnectingSupersedesOnlyThePreviousSocketOfThatPlayer()
    {
        await using var host = await Start();
        using var old = await host.Connect();
        using var bob = await host.Connect("bob");
        await host.AssertSnapshot(old);
        await host.AssertSnapshot(bob);
        using var current = await host.Connect();
        await host.AssertSnapshot(current);
        var close = await old.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), host.Token);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, close.CloseStatus);
        host.Snapshots.Publish(7, 1, 2, Field(103));
        await host.AssertSnapshot(current, 103);
        await host.AssertSnapshot(bob, 103);
    }

    [Fact]
    public async Task ReplayAfterLostReceiptUsesReceiverAndNewConnectionOnlyOnce()
    {
        await using var host = await Start();
        using var first = await host.Connect();
        await host.AssertSnapshot(first);
        var queued = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var resume = new ManualResetEventSlim();
        host.Receiver.OnQueued = () =>
        {
            queued.SetResult();
            resume.Wait(host.Token);
        };
        var id = Guid.NewGuid();
        var reply = new { BattleId = 7, ReplyToStep = 100, MessageId = id, Orders = new[] { new { Kind = "Move", ShipId = 11 } } };
        await host.Send(first, reply);
        var pending = first.ReceiveAsync(new ArraySegment<byte>(new byte[512]), host.Token);
        try
        {
            await queued.Task.WaitAsync(host.Token);
            Assert.False(pending.IsCompleted);
            first.Abort();
        }
        finally
        {
            resume.Set();
        }
        var disconnect = await Record.ExceptionAsync(() => pending);
        Assert.True(disconnect is OperationCanceledException or WebSocketException);
        host.Snapshots.Publish(7, 1, 2, Field(110));
        using var replacement = await host.Connect();
        await host.AssertSnapshot(replacement, 110);
        await host.Send(replacement, reply);
        await host.AssertReceipt(replacement, id, "Accepted");
        Assert.Equal(2, host.Receiver.Attempts.Count);
        Assert.All(host.Receiver.Attempts, p => Assert.Equal((100, id), (p.Step, p.Id)));
        Assert.Equal(BattleOrder.Move(1, 11), Assert.Single(Assert.Single(host.Receiver.Queue).Orders));
    }

    [Fact]
    public async Task InitialStepZeroIsAValidReply()
    {
        await using var host = await Start();
        host.Snapshots.Publish(8, 1, 2, Field(0));
        using var client = await host.Connect("alice", 8);
        await host.AssertSnapshot(client, 0, 8);
        var id = Guid.NewGuid();
        await host.Send(client, Empty(id, 0, 8));
        await host.AssertReceipt(client, id, "Accepted", 0, 8);
        Assert.Equal(0, Assert.Single(host.Receiver.Queue).Step);
    }

    [Fact]
    public async Task FullQueueAllowsRetryWithSameIdWhenSpaceReturns()
    {
        await using var host = await Start();
        host.Receiver.Capacity = 1;
        using var alice = await host.Connect();
        using var bob = await host.Connect("bob");
        await host.AssertSnapshot(alice);
        await host.AssertSnapshot(bob);
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        await host.Send(alice, Empty(first));
        await host.AssertReceipt(alice, first, "Accepted");
        await host.Send(bob, Empty(second));
        await host.AssertReceipt(bob, second, "RetryLater");
        Assert.True(host.Receiver.Queue.TryDequeue(out var packet));
        Assert.Equal(first, packet.Id);
        await host.Send(bob, Empty(second));
        await host.AssertReceipt(bob, second, "Accepted");
        Assert.Equal(second, Assert.Single(host.Receiver.Queue).Id);
    }

    [Theory]
    [InlineData(99, AgentReceipt.ClosedGeneration)]
    [InlineData(101, AgentReceipt.UnknownGeneration)]
    public async Task ForwardsStepAndReceiverDecisionUnchanged(int step, AgentReceipt decision)
    {
        await using var host = await Start();
        host.Receiver.Decision = decision;
        using var client = await host.Connect();
        await host.AssertSnapshot(client);
        var id = Guid.NewGuid();
        await host.Send(client, Empty(id, step));
        await host.AssertReceipt(client, id, decision.ToString(), step);
        Assert.Equal(step, Assert.Single(host.Receiver.Attempts).Step);
        Assert.Empty(host.Receiver.Queue);
    }

    [Fact]
    public async Task IsolatesBattlesForOnePlayerAndClosesRemovedBattle()
    {
        await using var host = await Start();
        host.Snapshots.Publish(8, 1, 3, Field(20));
        using var first = await host.Connect();
        using var second = await host.Connect("alice", 8);
        await host.AssertSnapshot(first);
        await host.AssertSnapshot(second, 20, 8);
        Assert.Throws<InvalidOperationException>(() => host.Snapshots.Publish(7, 3, 2, Field(101)));
        Assert.Throws<InvalidOperationException>(() => host.Snapshots.Publish(7, 1, 3, Field(101)));
        host.Snapshots.Publish(8, 1, 3, Field(21));
        await host.AssertSnapshot(second, 21, 8);
        host.Snapshots.Remove(7);
        host.Snapshots.Remove(7);
        var close = await first.ReceiveAsync(new ArraySegment<byte>(new byte[1024]), host.Token);
        Assert.Equal(WebSocketCloseStatus.NormalClosure, close.CloseStatus);
        var id = Guid.NewGuid();
        await host.Send(second, Empty(id, 21, 8));
        await host.AssertReceipt(second, id, "Accepted", 21, 8);
        Assert.Equal(8, Assert.Single(host.Receiver.Queue).BattleId);
    }

    [Theory]
    [InlineData(null, 7, HttpStatusCode.Unauthorized)]
    [InlineData("missing-id", 7, HttpStatusCode.Unauthorized)]
    [InlineData("eve", 7, HttpStatusCode.Forbidden)]
    [InlineData("alice", 9, HttpStatusCode.Forbidden)]
    public async Task RequiresParticipantSessionBeforeUpgrade(string? session, int battle, HttpStatusCode status)
    {
        await using var host = await Start();
        using var client = new ClientWebSocket();
        client.Options.CollectHttpResponseDetails = true;
        if (session != null)
            client.Options.SetRequestHeader("Authorization", session);
        var url = new UriBuilder(host.Url(battle)) { Scheme = "ws" }.Uri;
        await Assert.ThrowsAsync<WebSocketException>(() => client.ConnectAsync(url, host.Token));
        Assert.Equal(status, client.HttpStatusCode);
    }

    [Fact]
    public async Task RejectsPlainHttp()
    {
        await using var host = await Start();
        using var http = new HttpClient();
        http.DefaultRequestHeaders.Add("Authorization", "alice");
        using var response = await http.GetAsync(host.Url(), host.Token);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    [Theory]
    [InlineData("binary", WebSocketCloseStatus.InvalidMessageType)]
    [InlineData("oversize", WebSocketCloseStatus.MessageTooBig)]
    [InlineData("other-battle")]
    [InlineData("empty-id")]
    [InlineData("missing-step")]
    [InlineData("missing-kind")]
    [InlineData("null-orders")]
    [InlineData("bad-kind")]
    [InlineData("malformed")]
    public async Task RejectsInvalidMessagesBeforeReceiver(string scenario,
        WebSocketCloseStatus expected = WebSocketCloseStatus.InvalidPayloadData)
    {
        await using var host = await Start();
        using var client = await host.Connect();
        await host.AssertSnapshot(client);
        var id = Guid.NewGuid();
        var data = scenario switch
        {
            "oversize" => new byte[65536],
            "other-battle" => JsonSerializer.SerializeToUtf8Bytes(Empty(id, battle: 8)),
            "empty-id" => JsonSerializer.SerializeToUtf8Bytes(Empty(Guid.Empty)),
            "missing-step" => JsonSerializer.SerializeToUtf8Bytes(new { BattleId = 7, MessageId = id, Orders = Array.Empty<int>() }),
            "missing-kind" => JsonSerializer.SerializeToUtf8Bytes(new { BattleId = 7, ReplyToStep = 100, MessageId = id, Orders = new[] { new { ShipId = 11 } } }),
            "null-orders" => JsonSerializer.SerializeToUtf8Bytes(new { BattleId = 7, MessageId = id, ReplyToStep = 100, Orders = (int[]?)null }),
            "bad-kind" => JsonSerializer.SerializeToUtf8Bytes(new { BattleId = 7, MessageId = id, ReplyToStep = 100, Orders = new[] { new { Kind = 999, ShipId = 11 } } }),
            _ => "{"u8.ToArray()
        };
        var type = scenario == "binary" ? WebSocketMessageType.Binary : WebSocketMessageType.Text;
        await client.SendAsync(data, type, scenario != "oversize", host.Token);
        var result = await client.ReceiveAsync(new ArraySegment<byte>(new byte[256]), host.Token);
        Assert.Equal(expected, result.CloseStatus);
        Assert.Empty(host.Receiver.Attempts);
    }
}
