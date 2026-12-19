using System.Collections.Concurrent;
using System.Diagnostics;
using System.Threading.Channels;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed partial class SchedulerLoadTests
{
    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(4)]
    [InlineData(8)]
    public async Task MixedReceiverLoadWithResizing(int workers)
    {
        var warmup = Duration("SPACEBATTLE_LOAD_WARMUP_SECONDS", 0.2);
        var measurement = Duration("SPACEBATTLE_LOAD_SECONDS", 0.5);
        await new MixedLoad(workers).Run(warmup);
        var report = await new MixedLoad(workers).Run(measurement);
        output.WriteLine($"warmup target={warmup.TotalSeconds:F2}s; measurement target={measurement.TotalSeconds:F2}s");
        output.WriteLine(report);
    }

    private static TimeSpan Duration(string variable, double fallback) =>
        int.TryParse(Environment.GetEnvironmentVariable(variable), out var seconds) && seconds > 0
            ? TimeSpan.FromSeconds(seconds)
            : TimeSpan.FromSeconds(fallback);

    private sealed class MixedLoad(int workerCount)
    {
        private const int ActiveBattles = 24;
        private const int QuietBattles = 4;
        private const int Rounds = 48;
        private const int Senders = 8;
        private readonly MeasuredSink sink = new();
        private readonly Channel<SendWork>[] inboxes = Enumerable.Range(0, Senders)
            .Select(_ => Channel.CreateUnbounded<SendWork>(new UnboundedChannelOptions { SingleReader = true }))
            .ToArray();
        private readonly Timings receive = new(sampleEvery: 16);
        private readonly Timings execute = new(sampleEvery: 16);
        private readonly Timings cycle = new(sampleEvery: 16);
        private readonly Timings move = new(sampleEvery: 1);
        private readonly Timings removal = new(sampleEvery: 1);
        private int attempts, accepted, retried, processed;
        private int nextBattleId, waves, peakQueue, peakWaiting, peakReady, peakAssigned;

        public async Task<string> Run(TimeSpan target)
        {
            using var scheduler = new BattleScheduler(workerCount, sink, TimeSpan.FromSeconds(10), TimeProvider.System,
                pendingPacketCapacity: 1);
            using var limit = new CancellationTokenSource(target * 3 + TimeSpan.FromSeconds(30));
            using var process = Process.GetCurrentProcess();
            var agents = inboxes.Select(inbox => Task.Run(() => SendPackets(scheduler.Receiver, inbox, limit.Token))).ToArray();
            var initialHeap = GC.GetTotalMemory(forceFullCollection: true);
            var initialCpu = process.TotalProcessorTime;
            var wall = Stopwatch.StartNew();
            try
            {
                do
                {
                    await Wave(scheduler, limit.Token);
                    waves++;
                }
                while (wall.Elapsed < target);
            }
            finally
            {
                foreach (var inbox in inboxes)
                    inbox.Writer.TryComplete();
                await Task.WhenAll(agents).WaitAsync(limit.Token);
            }
            wall.Stop();
            process.Refresh();
            var cpu = process.TotalProcessorTime - initialCpu;
            var heap = GC.GetTotalMemory(forceFullCollection: true);

            Assert.Equal(accepted + retried, attempts);
            Assert.Equal(waves * (ActiveBattles + 1) * Rounds * 2, accepted);
            Assert.Equal(accepted, processed);
            Assert.All(scheduler.GetWorkerLoads(), load =>
            {
                Assert.Equal(BattleWorkerState.Available, load.State);
                Assert.Equal((0, 0), (load.AssignedBattles, load.QueueLength));
            });
            return FormattableString.Invariant($"""
                base workers={workerCount}; senders={Senders}; waves={waves}; battles={nextBattleId}; wall={wall.Elapsed.TotalSeconds:F3}s
                attempts={attempts}; accepted={accepted}; processed={processed}; RetryLater={retried}
                attempts/s={attempts / wall.Elapsed.TotalSeconds:F0}; accepted/s={accepted / wall.Elapsed.TotalSeconds:F0}; processed/s={processed / wall.Elapsed.TotalSeconds:F0}
                Receive p50/p95/p99 ms: {receive.Percentiles()}; execution: {execute.Percentiles()}; snapshot cycle: {cycle.Percentiles()}
                transfer ({waves * 2}) p50/p95/p99 ms: {move.Percentiles()}; retirement ({waves}): {removal.Percentiles()}
                sampled peaks total assigned/ready/waiting/queued={peakAssigned}/{peakReady}/{peakWaiting}/{peakQueue}; final assigned/queued=0/0
                process CPU={cpu.TotalSeconds:F3}s ({cpu.TotalSeconds / wall.Elapsed.TotalSeconds:F2} logical cores); working set={process.WorkingSet64 / 1048576d:F1} MiB
                managed live before/after full GC={initialHeap / 1048576d:F1}/{heap / 1048576d:F1} MiB
                """);
        }

        private async Task Wave(BattleScheduler scheduler, CancellationToken token)
        {
            var battles = new Dictionary<int, LoadGame>();
            LoadGame AddBattle(int? worker = null, bool quiet = false, int orders = 1)
            {
                var id = nextBattleId++;
                var battle = new Battle(10, 10);
                battle.AddShip(10, 1, new(1, 1), new(1, 0), 0);
                battle.AddShip(20, 2, new(8, 8), new(-1, 0), 0);
                var stats = new LoadGame(quiet, orders);
                battle.EventRecorded += e =>
                {
                    if (e.Kind != BattleEventKind.ShipDirectionChanged)
                        return;
                    var slot = e.PlayerId!.Value - 1;
                    if (--stats.Remaining[slot] == 0)
                    {
                        execute.Add(Stopwatch.GetTimestamp() - Volatile.Read(ref stats.SentAt[slot]));
                        Interlocked.Increment(ref processed);
                    }
                };
                stats.Proxy = scheduler.StartBattle(id, 1, 2, battle, worker);
                battles.Add(id, stats);
                return stats;
            }

            var first = AddBattle(worker: 0, orders: Receiver.MaxOrdersPerReply);
            AddBattle(orders: Receiver.MaxOrdersPerReply);
            for (var index = 2; index < ActiveBattles; index++)
                AddBattle();
            for (var index = 0; index < QuietBattles; index++)
                AddBattle(quiet: true);

            var remaining = ActiveBattles + 1;
            var publications = 0;
            Task? topology = null;
            while (remaining > 0)
            {
                var published = await sink.Requests.Reader.ReadAsync(token);
                var request = published.Request;
                var game = battles[request.BattleId];
                if (game.Quiet)
                    continue;

                if (game.PublishedAt != 0)
                    cycle.Add(published.At - game.PublishedAt);
                game.PublishedAt = published.At;
                if (game.Rounds++ == Rounds)
                {
                    await game.Proxy.StopAsync().WaitAsync(token);
                    remaining--;
                    continue;
                }

                Queue(request, game, slot: 0);
                Queue(request, game, slot: 1);
                if (topology is null)
                {
                    var extra = scheduler.AddWorker();
                    var opposite = AddBattle(worker: extra);
                    topology = Resize(scheduler, extra, first.Proxy, opposite.Proxy, token);
                }
                if (++publications % 64 == 1)
                    SampleLoad(scheduler);
            }

            await topology!.WaitAsync(token);
            SampleLoad(scheduler);
            foreach (var quiet in battles.Values.Where(game => game.Quiet))
                await quiet.Proxy.StopAsync().WaitAsync(token);
            while (sink.Requests.Reader.TryRead(out _)) { } // only undelivered quiet snapshots can remain
        }

        private async Task Resize(BattleScheduler scheduler, int added, GameProxy first, GameProxy opposite, CancellationToken token)
        {
            await Task.WhenAll(Move(first, added, token), Move(opposite, 0, token));
            var start = Stopwatch.GetTimestamp();
            Assert.True(await scheduler.RemoveWorkerAsync(added).WaitAsync(token));
            removal.Add(Stopwatch.GetTimestamp() - start);
        }

        private async Task Move(GameProxy game, int worker, CancellationToken token)
        {
            var start = Stopwatch.GetTimestamp();
            Assert.True(await game.MoveToAsync(worker).WaitAsync(token));
            move.Add(Stopwatch.GetTimestamp() - start);
        }

        private void Queue(BattleSnapshotRequest request, LoadGame game, int slot)
        {
            var player = slot == 0 ? request.Player1Id : request.Player2Id;
            var order = BattleOrder.RotateClockwise(player, player * 10);
            var packet = new SendWork(request.BattleId, request.Snapshot.Step, player, Guid.NewGuid(), game, slot,
                Enumerable.Repeat(order, game.Orders).ToArray());
            inboxes[request.BattleId % (Senders / 2) * 2 + slot].Writer.TryWrite(packet);
        }

        private async Task SendPackets(Receiver receiver, Channel<SendWork> inbox, CancellationToken token)
        {
            await foreach (var packet in inbox.Reader.ReadAllAsync(token))
            {
                packet.Game.Remaining[packet.Slot] = packet.Orders.Length;
                var start = Stopwatch.GetTimestamp();
                Volatile.Write(ref packet.Game.SentAt[packet.Slot], start);
                var receipt = receiver.Receive(packet.Battle, packet.Player, packet.Step, packet.Id, packet.Orders);
                receive.Add(Stopwatch.GetTimestamp() - start);
                Interlocked.Increment(ref attempts);
                if (receipt == ReplyReceipt.RetryLater)
                {
                    Interlocked.Increment(ref retried);
                    await Task.Yield();
                    inbox.Writer.TryWrite(packet);
                }
                else
                {
                    Assert.Equal(ReplyReceipt.Accepted, receipt);
                    Interlocked.Increment(ref accepted);
                }
            }
        }

        private void SampleLoad(BattleScheduler scheduler)
        {
            var loads = scheduler.GetWorkerLoads();
            peakAssigned = Math.Max(peakAssigned, loads.Sum(load => load.AssignedBattles));
            peakReady = Math.Max(peakReady, loads.Sum(load => load.ReadyBattles));
            peakWaiting = Math.Max(peakWaiting, loads.Sum(load => load.WaitingBattles));
            peakQueue = Math.Max(peakQueue, loads.Sum(load => load.QueueLength));
        }
    }

    private sealed class LoadGame(bool quiet, int orders)
    {
        public bool Quiet { get; } = quiet;
        public int Orders { get; } = orders;
        public int Rounds { get; set; }
        public long PublishedAt { get; set; }
        public GameProxy Proxy { get; set; } = null!;
        public long[] SentAt { get; } = new long[2];
        public int[] Remaining { get; } = new int[2];
    }

    private sealed record SendWork(int Battle, int Step, int Player, Guid Id, LoadGame Game, int Slot, BattleOrder[] Orders);

    private sealed class MeasuredSink : IBattleSnapshotSink
    {
        public Channel<(BattleSnapshotRequest Request, long At)> Requests { get; } =
            Channel.CreateUnbounded<(BattleSnapshotRequest, long)>(new UnboundedChannelOptions { SingleReader = true });

        public void Enqueue(BattleSnapshotRequest request) => Requests.Writer.TryWrite((request, Stopwatch.GetTimestamp()));
    }

    private sealed class Timings(int sampleEvery)
    {
        private readonly ConcurrentQueue<long> ticks = new();
        private int count;

        public void Add(long elapsed)
        {
            if ((Interlocked.Increment(ref count) - 1) % sampleEvery == 0)
                ticks.Enqueue(elapsed);
        }

        public string Percentiles()
        {
            var sorted = ticks.Order().ToArray();
            return FormattableString.Invariant($"{At(50):F3}/{At(95):F3}/{At(99):F3}");

            double At(int percentile) =>
                sorted[(int)Math.Ceiling(sorted.Length * percentile / 100d) - 1] * 1000d / Stopwatch.Frequency;
        }
    }
}
