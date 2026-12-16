using System.Diagnostics;
using System.Net.WebSockets;
using Xunit.Abstractions;
using static SpaceBattle.UnitTests.AgentWebSocketHost;

namespace SpaceBattle.UnitTests;

public class AgentWebSocketLoadTests(ITestOutputHelper output)
{
    [Theory]
    [InlineData(1, 2000)]
    [InlineData(16, 750)]
    public async Task TwoAgentsPerBattleReplyToServerPushUnderLoad(int battles, int rounds)
    {
        const int warmup = 100;
        await using var host = await Start();
        var clients = new List<(int Battle, ClientWebSocket Alice, ClientWebSocket Bob)>();

        async Task<double> Reply(ClientWebSocket client, int battle, int step, int ship)
        {
            var snapshot = await host.Read(client);
            Assert.Equal("Snapshot", snapshot.GetProperty("Type").GetString());
            Assert.Equal(battle, snapshot.GetProperty("BattleId").GetInt32());
            Assert.Equal(step, snapshot.GetProperty("Step").GetInt32());
            var id = Guid.NewGuid();
            var reply = new
            {
                BattleId = battle, ReplyToStep = step, MessageId = id,
                Orders = new[] { new { Kind = "Move", ShipId = ship } }
            };
            long start = Stopwatch.GetTimestamp();
            await host.Send(client, reply);
            await host.AssertReceipt(client, id, "Accepted", step, battle);
            return Stopwatch.GetElapsedTime(start).TotalMilliseconds;
        }

        async Task<double[]> RunBattle((int Battle, ClientWebSocket Alice, ClientWebSocket Bob) pair, int start, int count)
        {
            var samples = new double[2 * count];
            for (int i = 0; i < count; i++)
            {
                int step = start + i;
                host.Snapshots.Publish(pair.Battle, 1, 2, Field(step));
                var replies = await Task.WhenAll(Reply(pair.Alice, pair.Battle, step, 11),
                    Reply(pair.Bob, pair.Battle, step, 22));
                replies.CopyTo(samples, i * 2);
            }
            return samples;
        }

        try
        {
            for (int battle = 1; battle <= battles; battle++)
            {
                host.Snapshots.Publish(battle, 1, 2, Field(100));
                var alice = await host.Connect("alice", battle);
                var bob = await host.Connect("bob", battle);
                clients.Add((battle, alice, bob));
                await host.AssertSnapshot(alice, 100, battle);
                await host.AssertSnapshot(bob, 100, battle);
            }
            await Task.WhenAll(clients.Select(c => RunBattle(c, 101, warmup)));
            var timer = Stopwatch.StartNew();
            var samples = await Task.WhenAll(clients.Select(c => RunBattle(c, 101 + warmup, rounds)));
            timer.Stop();

            Assert.Equal(2 * battles * (warmup + rounds), host.Receiver.Queue.Count);
            var timings = samples.SelectMany(x => x).Order().ToArray();
            double Percentile(int p) => timings[timings.Length * p / 100 - 1];
            var rate = timings.Length / timer.Elapsed.TotalSeconds;
            output.WriteLine($"{battles} x {rounds} rounds in {timer.Elapsed.TotalSeconds:F3} s, {rate:F0} replies/s, {3 * rate:F0} messages/s");
            output.WriteLine($"Reply to receipt RTT (ms): p50={Percentile(50):F3}, p95={Percentile(95):F3}, p99={Percentile(99):F3}");
        }
        finally
        {
            foreach (var pair in clients)
            {
                pair.Alice.Dispose();
                pair.Bob.Dispose();
            }
        }
    }
}
