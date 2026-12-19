using System.Diagnostics;
using SpaceBattle.Core;

namespace SpaceBattle.UnitTests;

public sealed partial class BattleAgentEndpointTests
{
    [Fact]
    [Trait("Category", "Load")]
    public async Task SyntheticLoadMeasuresAdmissionAndExecutionOverWebSockets()
    {
        const int battleCount = 12;
        const int generations = 2_000;
        var games = new List<(GameProxy Game, Agent Alice, Agent Bob, AgentSamples First, AgentSamples Second)>();
        try
        {
            for (var id = 1; id <= battleCount; id++)
            {
                var battle = CreateBattle(meteorites: false);
                var first = new AgentSamples(generations);
                var second = new AgentSamples(generations);
                battle.EventRecorded += e =>
                {
                    if (e.Kind == BattleEventKind.ShipDirectionChanged)
                        (e.PlayerId == alice.PlayerId ? first : second).Executed();
                };
                var game = Start(battle, id);
                var a = await Connect(alice, id);
                try
                {
                    games.Add((game, a, await Connect(bob, id), first, second));
                }
                catch
                {
                    a.Dispose();
                    throw;
                }
            }

            var start = Stopwatch.GetTimestamp();
            await Task.WhenAll(games.SelectMany(game => new[]
            {
                Drive(game.Alice, 10, game.First),
                Drive(game.Bob, 20, game.Second)
            }));
            await Task.WhenAll(games.Select(game => game.Game.StopAsync())).WaitAsync(Token);
            var elapsed = Stopwatch.GetElapsedTime(start).TotalSeconds;
            var samples = games.SelectMany(game => new[] { game.First, game.Second }).ToArray();
            var sent = battleCount * 2 * generations;
            var accepted = samples.Sum(agent => agent.Accepted);
            var executed = samples.Sum(agent => agent.ExecutionCount);
            var retries = samples.Sum(agent => agent.RetryLater);
            var replays = samples.Sum(agent => agent.Replays);
            var rejected = samples.Sum(agent => agent.Rejected);
            var lost = sent - executed;
            Assert.Equal(sent, accepted);
            Assert.Equal(sent, executed);
            Assert.Equal(0, rejected);
            Assert.Equal(0, lost);

            output.WriteLine(FormattableString.Invariant(
                $"connections={battleCount * 2}, battles={battleCount}, workers={WorkerCount}, seconds={elapsed:F6}, accepted={accepted}, executed={executed}, packets_per_second={executed / elapsed:F2}, replays={replays}, retryLater={retries}, rejected={rejected}, lost={lost}"));
            ReportLatency("receipt_ms", samples.SelectMany(agent => agent.ReceiptMs));
            ReportLatency("execution_ms", samples.SelectMany(agent => agent.ExecutionMs));
        }
        finally
        {
            foreach (var (_, a, b, _, _) in games)
            {
                a.Dispose();
                b.Dispose();
            }
        }

        static async Task Drive(Agent agent, int shipId, AgentSamples samples)
        {
            object[] orders = [new { ShipId = shipId, Kind = "RotateClockwise" }];
            for (var index = 0; index < generations; index++)
            {
                var snapshot = await agent.Snapshot();
                var id = Guid.NewGuid();
                samples.Started[index] = Stopwatch.GetTimestamp();
                while (true)
                {
                    await agent.Reply(snapshot.Step, id, orders);
                    var status = await agent.ReadStatus(snapshot.Step, id);
                    if (status == "RetryLater")
                    {
                        samples.RetryLater++;
                        await Task.Yield();
                        continue;
                    }
                    if (status == "Rejected")
                        samples.Rejected++;
                    Assert.Equal("Accepted", status);
                    samples.Accepted++;
                    samples.ReceiptMs[index] = Stopwatch.GetElapsedTime(samples.Started[index]).TotalMilliseconds;
                    break;
                }

                if (index % 64 == 0)
                {
                    await agent.Reply(snapshot.Step, id, orders);
                    await agent.Receipt(snapshot.Step, id, "Accepted");
                    samples.Replays++;
                }
            }
        }
    }

    private void ReportLatency(string name, IEnumerable<double> measurements)
    {
        var sorted = measurements.Order().ToArray();
        double Percentile(double percentile) => sorted[(int)Math.Ceiling(sorted.Length * percentile) - 1];
        output.WriteLine(FormattableString.Invariant(
            $"{name}: p50={Percentile(0.50):F4}, p95={Percentile(0.95):F4}, p99={Percentile(0.99):F4}"));
    }

    private sealed class AgentSamples(int count)
    {
        public long[] Started { get; } = new long[count];
        public double[] ReceiptMs { get; } = new double[count];
        public double[] ExecutionMs { get; } = new double[count];
        public int Accepted { get; set; }
        public int ExecutionCount { get; private set; }
        public int RetryLater { get; set; }
        public int Replays { get; set; }
        public int Rejected { get; set; }

        public void Executed()
        {
            var index = ExecutionCount++;
            ExecutionMs[index] = Stopwatch.GetElapsedTime(Started[index]).TotalMilliseconds;
        }
    }
}
