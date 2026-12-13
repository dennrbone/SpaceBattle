using System.Diagnostics;
using System.Threading.Channels;
using SpaceBattle.Core;
using Xunit.Abstractions;

namespace SpaceBattle.UnitTests;

public sealed partial class SchedulerLoadTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ReceiverThroughputAndOrderLatency()
    {
        const int battleCount = 64;
        const int workerCount = 4;
        const int rounds = 400;
        const int total = battleCount * rounds * 2;
        var timeout = TimeSpan.FromMinutes(2);
        var sink = new LoadSink();
        using var scheduler = new BattleScheduler(workerCount, sink);
        var sentAt = new long[battleCount, 2];
        var latencies = new long[total];
        var games = new GameProxy[battleCount];
        var battles = new Battle[battleCount];
        var roundsSent = new int[battleCount];
        var processed = 0;
        for (var index = 0; index < battleCount; index++)
        {
            var battleId = index;
            var battle = new Battle(10, 10);
            battle.AddShip(10, 1, new(1, 1), new(1, 0), 0);
            battle.AddShip(20, 2, new(8, 8), new(-1, 0), 0);
            battle.EventRecorded += e =>
            {
                if (e.Kind == BattleEventKind.ShipDirectionChanged)
                {
                    var end = Stopwatch.GetTimestamp();
                    var start = Volatile.Read(ref sentAt[battleId, e.PlayerId!.Value - 1]);
                    latencies[Interlocked.Increment(ref processed) - 1] = end - start;
                }
            };
            battles[index] = battle;
        }

        var attempts = 0;
        var accepted = 0;
        var completed = 0;
        var clock = Stopwatch.StartNew();
        for (var index = 0; index < battleCount; index++)
            games[index] = scheduler.StartBattle(index, 1, 2, battles[index]);

        using var limit = new CancellationTokenSource(timeout);
        while (completed < battleCount)
        {
            var request = await sink.Requests.Reader.ReadAsync(limit.Token);
            var id = request.BattleId;
            if (roundsSent[id] == rounds)
            {
                await games[id].StopAsync().WaitAsync(timeout);
                completed++;
                continue;
            }

            var transfer = roundsSent[id] == rounds / 2
                ? games[id].MoveToAsync((id + 1) % workerCount)
                : null;
            Reply(request, request.Player1Id, 10);
            Reply(request, request.Player2Id, 20);
            roundsSent[id]++;
            if (transfer is not null)
                Assert.True(await transfer.WaitAsync(timeout));
        }
        clock.Stop();

        Assert.Equal((total, total, total), (attempts, accepted, processed));
        Array.Sort(latencies);
        output.WriteLine(FormattableString.Invariant($"""
            battles={battleCount}; workers={workerCount}; rounds={rounds}; transfers={battleCount}
            elapsed={clock.Elapsed.TotalSeconds:F3} s; attempts={attempts} ({attempts / clock.Elapsed.TotalSeconds:F0}/s)
            accepted={accepted} ({accepted / clock.Elapsed.TotalSeconds:F0}/s); processed={processed} ({processed / clock.Elapsed.TotalSeconds:F0}/s)
            latency p50={MillisecondsAt(50):F3} ms; p95={MillisecondsAt(95):F3} ms; p99={MillisecondsAt(99):F3} ms
            """));

        void Reply(BattleSnapshotRequest request, int player, int ship)
        {
            var order = BattleOrder.RotateClockwise(player, ship);
            var messageId = Guid.NewGuid();
            attempts++;
            Volatile.Write(ref sentAt[request.BattleId, player - 1], Stopwatch.GetTimestamp());
            Assert.Equal(ReplyReceipt.Accepted, scheduler.Receiver.Receive(
                request.BattleId, player, request.Snapshot.Step, messageId, [order]));
            accepted++;
        }

        double MillisecondsAt(int percentile) =>
            latencies[(int)Math.Ceiling(latencies.Length * percentile / 100d) - 1] * 1000d / Stopwatch.Frequency;
    }

    private sealed class LoadSink : IBattleSnapshotSink
    {
        public Channel<BattleSnapshotRequest> Requests { get; } =
            Channel.CreateUnbounded<BattleSnapshotRequest>(new UnboundedChannelOptions { SingleReader = true });

        public void Enqueue(BattleSnapshotRequest request) => Requests.Writer.TryWrite(request);
    }
}
