using System.Collections.Concurrent;
using System.Diagnostics;
using SpaceBattle.Core;
using Xunit.Abstractions;

namespace SpaceBattle.UnitTests;

public sealed class BattleMigrationLoadTests(ITestOutputHelper output)
{
    [Fact]
    public async Task ConcurrentBattlesAndRepeatedTransfersOverRealNetwork()
    {
        const int battlesPerHost = 6;
        const int turnsPerBattle = 24;
        await using var cluster = await MigrationCluster.StartAsync();
        var moves = new ConcurrentBag<double>();
        var latencies = new ConcurrentBag<double>();
        var work = Enumerable.Range(0, battlesPerHost).SelectMany(index => new[]
        {
            (Home: cluster.A, Other: cluster.B, Id: index + 10, Moves: index < battlesPerHost - 1),
            (Home: cluster.B, Other: cluster.A, Id: MigrationCluster.Node1FirstBattle + index + 10, Moves: index < battlesPerHost - 1)
        }).ToArray();
        await Task.WhenAll(work.Select(item => item.Home.CreateAsync(item.Id, Refueling(turnsPerBattle))));
        var initialBytes = await WrittenBytes();
        var timer = Stopwatch.StartNew();
        var results = await Task.WhenAll(work.Select(item => RunBattle(item.Home, item.Other, item.Id, item.Moves)));
        timer.Stop();
        var bytes = await WrittenBytes() - initialBytes;
        var accepted = results.Sum(result => result.Accepted);
        var executed = results.Sum(result => result.Executed);
        var lost = results.Sum(result => result.Lost);
        var duplicates = results.Sum(result => result.Duplicates);

        Assert.Equal(20, moves.Count);
        Assert.Equal(work.Length * turnsPerBattle * 2, accepted);
        Assert.Equal(accepted, executed);
        Assert.Equal(0, lost);
        Assert.Equal(0, duplicates);
        output.WriteLine(FormattableString.Invariant(
            $"battles={work.Length} transfers={moves.Count} elapsed_s={timer.Elapsed.TotalSeconds:F4} accepted={accepted} executed={executed} lost={lost} duplicate_executions={duplicates} packets_s={executed / timer.Elapsed.TotalSeconds:F2} bytes_written={bytes}"));
        output.WriteLine(Quantiles("receipt_ms", latencies));
        output.WriteLine(Quantiles("pause_to_confirm_ms", moves));

        async Task<long> WrittenBytes()
        {
            var samples = await Task.WhenAll(cluster.A.CheckpointWithBytesAsync(work[0].Id),
                cluster.B.CheckpointWithBytesAsync(work[1].Id));
            return samples.Sum(sample => sample.BytesWritten);
        }

        async Task<(int Accepted, int Executed, int Lost, int Duplicates)> RunBattle(MigrationCluster.Node owner,
            MigrationCluster.Node peer, int id, bool move)
        {
            MigrationCluster.Agent? alice = null, bob = null;
            var sent = new Dictionary<Guid, (int Player, int Amount)>();
            try
            {
                alice = await owner.ConnectAsync(id, "alice");
                bob = await owner.ConnectAsync(id, "bob");
                for (var turn = 0; turn < turnsPerBattle; turn++)
                {
                    var step = await alice.SnapshotAsync();
                    Assert.Equal(step, await bob.SnapshotAsync());
                    if (move && turn is 8 or 16)
                    {
                        var transfer = await owner.MoveAsync(id, peer, Guid.NewGuid());
                        Assert.Equal("Committed", BattleMigrationIntegrationTests.Phase(transfer));
                        moves.Add(transfer.GetProperty("pauseMilliseconds").GetDouble());
                        await alice.NextAsync("battleMoved");
                        alice.Dispose();
                        bob.Dispose();
                        (owner, peer) = (peer, owner);
                        alice = await owner.ConnectAsync(id, "alice");
                        bob = await owner.ConnectAsync(id, "bob");
                        Assert.Equal(step, await alice.SnapshotAsync());
                        Assert.Equal(step, await bob.SnapshotAsync());
                    }

                    var first = Guid.NewGuid();
                    var second = Guid.NewGuid();
                    var amount = turn + 1;
                    sent.Add(first, (1, amount));
                    sent.Add(second, (2, amount));
                    await Task.WhenAll(SendAsync(alice, step, first, 10, amount), SendAsync(bob, step, second, 20, amount));
                }
                await alice.SnapshotAsync();
                var snapshot = await owner.CheckpointAsync(id);
                var accepted = snapshot.Accepted.Select(packet => (packet.PlayerId, Assert.Single(packet.Orders).TransferAmount)).ToArray();
                var executed = snapshot.Battle.Events.Where(evt => evt.Kind == BattleEventKind.FuelTransferred)
                    .Select(evt => (evt.PlayerId!.Value, evt.Amount!.Value)).ToArray();
                Assert.Equal(accepted, executed);
                Assert.All(snapshot.Accepted, packet =>
                    Assert.Equal(sent[packet.MessageId], (packet.PlayerId, packet.Orders[0].TransferAmount)));
                Assert.Equal(sent.Count, snapshot.Battle.Events.Count(evt => evt.Kind == BattleEventKind.OrderReceived));
                return (accepted.Length, executed.Length, sent.Values.Except(executed).Count(),
                    executed.GroupBy(entry => entry).Sum(entries => entries.Count() - 1));
            }
            finally
            {
                alice?.Dispose();
                bob?.Dispose();
            }
        }

        async Task SendAsync(MigrationCluster.Agent agent, int step, Guid messageId, int ship, int amount)
        {
            var elapsed = Stopwatch.StartNew();
            string receipt;
            do
            {
                receipt = await agent.ReplyAsync(step, messageId, new AgentOrder(ship, BattleOrderKind.Refuel, ship + 1, amount));
            } while (receipt == "retryLater");
            Assert.Equal("accepted", receipt);
            latencies.Add(elapsed.Elapsed.TotalMilliseconds);
        }
    }

    [Fact]
    public async Task LongBattleKeepsWritingOnlyNewProgressBetweenCheckpoints()
    {
        const int windows = 4;
        const int turnsPerWindow = 100;
        const int id = 100;
        const int turns = windows * turnsPerWindow;
        await using var cluster = await MigrationCluster.StartAsync();
        var node = cluster.A;
        await node.CreateAsync(id, Refueling(turns));
        using var a = await node.ConnectAsync(id, "alice");
        using var b = await node.ConnectAsync(id, "bob");
        var state = await node.CheckpointWithBytesAsync(id);
        var initialBytes = state.BytesWritten;
        var total = Stopwatch.StartNew();
        var sent = new Dictionary<Guid, (int Player, int Amount)>();
        var latencies = new List<double>();
        var step = await a.SnapshotAsync();
        Assert.Equal(step, await b.SnapshotAsync());
        for (var window = 0; window < windows; window++)
        {
            var windowTimer = Stopwatch.StartNew();
            for (var turn = 0; turn < turnsPerWindow; turn++)
            {
                var amount = window * turnsPerWindow + turn + 1;
                var first = Guid.NewGuid();
                var second = Guid.NewGuid();
                sent.Add(first, (1, amount));
                sent.Add(second, (2, amount));
                var samples = await Task.WhenAll(Send(a, first, 10, amount), Send(b, second, 20, amount));
                latencies.AddRange(samples);
                step = await a.SnapshotAsync();
                Assert.Equal(step, await b.SnapshotAsync());
            }
            var checkpoint = await node.CheckpointWithBytesAsync(id);
            var position = (window + 1) * turnsPerWindow;
            Assert.Equal(position * 2, checkpoint.State.Accepted.Length);
            output.WriteLine(FormattableString.Invariant(
                $"turns={position} window_bytes={checkpoint.BytesWritten - state.BytesWritten} packets_s={2 * turnsPerWindow / windowTimer.Elapsed.TotalSeconds:F2}"));
            output.WriteLine(Quantiles("window_receipt_ms", latencies.TakeLast(turnsPerWindow * 2)));
            state = checkpoint;
        }

        var executed = state.State.Battle.Events.Where(evt => evt.Kind == BattleEventKind.FuelTransferred)
            .Select(evt => (evt.PlayerId!.Value, evt.Amount!.Value)).ToArray();
        Assert.Equal(state.State.Accepted.Select(packet => sent[packet.MessageId]), executed);
        Assert.Equal(sent.Count, state.State.Accepted.Select(packet => packet.MessageId).Distinct().Count());
        Assert.Equal(sent.Count, executed.Distinct().Count());
        output.WriteLine(FormattableString.Invariant(
            $"turns={turns} accepted={sent.Count} executed={executed.Length} lost=0 duplicate_executions=0 elapsed_s={total.Elapsed.TotalSeconds:F4} packets_s={executed.Length / total.Elapsed.TotalSeconds:F2} bytes_written={state.BytesWritten - initialBytes}"));
        output.WriteLine(Quantiles("receipt_ms", latencies));

        async Task<double> Send(MigrationCluster.Agent agent, Guid id, int ship, int amount)
        {
            var clock = Stopwatch.StartNew();
            string receipt;
            do
            {
                receipt = await agent.ReplyAsync(step, id, new AgentOrder(ship, BattleOrderKind.Refuel, ship + 1, amount));
            } while (receipt == "retryLater");
            Assert.Equal("accepted", receipt);
            return clock.Elapsed.TotalMilliseconds;
        }
    }

    private static BattleConfig Refueling(int turns) => new()
    {
        Width = 60,
        Height = 50,
        RefuelEnabled = true,
        MaxFuelTransfer = turns,
        InitialShips = [
            new(10, 1, new(5, 5), 0, 0), new(11, 1, new(4, 5), 0, Math.Max(1000, turns * turns), IsTanker: true),
            new(20, 2, new(55, 45), 0, 0), new(21, 2, new(54, 45), 0, Math.Max(1000, turns * turns), IsTanker: true)
        ]
    };

    private static string Quantiles(string label, IEnumerable<double> samples)
    {
        var sorted = samples.Order().ToArray();
        double Percentile(double ratio) => sorted[(int)Math.Ceiling(sorted.Length * ratio) - 1];
        return FormattableString.Invariant(
            $"{label} p50={Percentile(0.50):F4} p95={Percentile(0.95):F4} p99={Percentile(0.99):F4}");
    }
}
