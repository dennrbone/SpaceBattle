using System.Diagnostics;
using System.Net.WebSockets;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleAgentEndpointTests
{
    [Fact]
    [Trait("Category", "Load")]
    public async Task SyntheticLoadWithTwoAgentsMeasuresConfirmedThroughputAndLatency()
    {
        timeout.CancelAfter(TimeSpan.FromMinutes(2));
        receiver.AutoAccept = true;
        using var a = await Connect(alice);
        using var b = await Connect(bob);
        await ReadSnapshot(a, 0);
        await ReadSnapshot(b, 0);

        await RunBatchAsync(a, b, perClient: 500);
        var (latencies, elapsed) = await RunBatchAsync(a, b, perClient: 10_000);
        Array.Sort(latencies);
        var rate = latencies.Length / elapsed.TotalSeconds;
        double Percentile(int p) => latencies[(int)Math.Ceiling(p * latencies.Length / 100d) - 1];

        output.WriteLine(FormattableString.Invariant(
            $"clients=2 confirmed={latencies.Length} seconds={elapsed.TotalSeconds:F6} confirmed/s={rate:F1} messages/s={2 * rate:F1}"));
        output.WriteLine(FormattableString.Invariant(
            $"RTT_ms mean={latencies.Average():F4} p50={Percentile(50):F4} p95={Percentile(95):F4} p99={Percentile(99):F4}"));
        await a.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
        await b.CloseAsync(WebSocketCloseStatus.NormalClosure, "", Token);
    }

    private async Task<(double[] Latencies, TimeSpan Elapsed)> RunBatchAsync(
        ClientWebSocket a, ClientWebSocket b, int perClient)
    {
        var count = perClient * 2;
        var latencies = new double[count];
        var ids = Enumerable.Range(0, count).Select(_ => Guid.NewGuid()).ToArray();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        async Task RunClientAsync(ClientWebSocket socket, int shipId, int offset)
        {
            var buffer = new byte[1024];
            object[] orders = [new { Kind = "Move", ShipId = shipId }];
            await start.Task;
            for (var i = offset; i < offset + perClient; i++)
            {
                var sent = Stopwatch.GetTimestamp();
                await Reply(socket, 0, ids[i], orders);
                var receipt = await ReadMessage(socket, buffer);
                latencies[i] = Stopwatch.GetElapsedTime(sent).TotalMilliseconds;
                Assert.Equal(ids[i], receipt.GetProperty("MessageId").GetGuid());
                Assert.Equal(battleId, receipt.GetProperty("BattleId").GetInt32());
                Assert.Equal(0, receipt.GetProperty("ReplyToStep").GetInt32());
                Assert.Equal("Accepted", receipt.GetProperty("Status").GetString());
            }
        }

        var clients = Task.WhenAll(RunClientAsync(a, 10, 0), RunClientAsync(b, 20, perClient));
        var started = Stopwatch.GetTimestamp();
        start.SetResult();
        await clients;
        var elapsed = Stopwatch.GetElapsedTime(started);

        // Verify every receiver call outside the timed interval, regardless of arrival order.
        var expected = ids.Select((id, i) => (id, order: i < perClient
            ? BattleOrder.Move(alice.PlayerId, 10)
            : BattleOrder.Move(bob.PlayerId, 20))).ToDictionary(item => item.id, item => item.order);
        while (receiver.HasPacket)
        {
            var packet = await receiver.Next(Token);
            Assert.True(expected.Remove(packet.MessageId, out var order));
            Assert.Equal((battleId, order.PlayerId, 0), (packet.BattleId, packet.PlayerId, packet.ReplyToStep));
            Assert.Equal(order, Assert.Single(packet.Orders));
        }
        Assert.Empty(expected);
        return (latencies, elapsed);
    }
}
