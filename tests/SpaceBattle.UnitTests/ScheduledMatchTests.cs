using SpaceBattle.Core;
using SpaceBattle.Server;
using static SpaceBattle.UnitTests.MatchmakingAndServerTests;

namespace SpaceBattle.UnitTests;

public sealed class ScheduledMatchTests
{
    [Fact]
    public async Task WorkerCanStartAnAssignedMatchAndReadTheSameResultOnRetry()
    {
        using var server = new BattleServer(commandQuantum: 1);
        var (lobby, battle) = CreateMatch(ValidFireProgram, ValidRotateProgram);

        var result = await server.RunMatchedBattleAsync(lobby, battle.BattleId).WaitAsync(ServerQueueTests.Timeout);

        Assert.Equal(battle.Player1Id, result.WinnerPlayerId);
        Assert.Equal(AssignedBattleState.Completed, lobby.GetBattle(battle.BattleId).State);
        Assert.Equal(result, await server.RunMatchedBattleAsync(lobby, battle.BattleId).WaitAsync(ServerQueueTests.Timeout));
        Assert.Single(lobby.GetMatchHistory());
    }

    [Fact]
    public async Task ASecondExecutionCannotOwnTheSameMatch()
    {
        using var server = new BattleServer(commandQuantum: 1);
        var (lobby, battle) = CreateMatch(ValidFireProgram, ValidRotateProgram);
        lobby.StartBattle(battle.BattleId);
        using var observer = new BlockingObserver();
        using var subscription = lobby.SubscribeToBattle(battle.BattleId, observer);
        var first = server.RunMatchedBattleAsync(lobby, battle.BattleId);

        try
        {
            await observer.Entered.Task.WaitAsync(ServerQueueTests.Timeout);
            var duplicate = await Assert.ThrowsAsync<InvalidOperationException>(
                () => server.RunMatchedBattleAsync(lobby, battle.BattleId));
            Assert.Contains("already scheduled", duplicate.Message);
        }
        finally
        {
            observer.Release();
        }

        Assert.Equal(battle.Player1Id, (await first.WaitAsync(ServerQueueTests.Timeout)).WinnerPlayerId);
    }

    [Fact]
    public async Task TurnLimitLeavesAnUnfinishedMatchAvailableForLaterTurns()
    {
        using var server = new BattleServer();
        var (lobby, battle) = CreateMatch(ValidRotateProgram, ValidRotateProgram);

        var failure = await Assert.ThrowsAsync<InvalidOperationException>(
            () => server.RunMatchedBattleAsync(lobby, battle.BattleId, maxTurns: 1));
        Assert.Contains("turn limit", failure.Message);
        Assert.Equal(AssignedBattleState.Running, lobby.GetBattle(battle.BattleId).State);
        Assert.Empty(lobby.GetMatchHistory());
        var next = lobby.ExecuteBattleTurn(battle.BattleId);
        Assert.Equal(2, next.Step);
    }

    [Fact]
    public async Task InvalidArgumentsAndUnknownMatchFailWithoutStoppingTheWorker()
    {
        using var server = new BattleServer(workerCount: 1);
        var (lobby, battle) = CreateMatch(ValidFireProgram, ValidRotateProgram);
        await Assert.ThrowsAsync<ArgumentNullException>("lobby", () => server.RunMatchedBattleAsync(null!, battle.BattleId));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("maxTurns", () => server.RunMatchedBattleAsync(lobby, battle.BattleId, 0));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>("turnInterval", () =>
            server.RunMatchedBattleAsync(lobby, battle.BattleId, turnInterval: TimeSpan.FromMilliseconds(-1)));
        await Assert.ThrowsAsync<KeyNotFoundException>(() => server.RunMatchedBattleAsync(lobby, -1));
        Assert.Equal(battle.Player1Id, (await server.RunMatchedBattleAsync(lobby, battle.BattleId)).WinnerPlayerId);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PacedTurnRetriesBackpressureAndReportsShutdown(bool stopped)
    {
        var (lobby, battle) = CreateMatch(ValidRotateProgram, ValidRotateProgram);
        var attempts = 0;
        var match = new ScheduledMatch(lobby, battle.BattleId, 2, TimeSpan.FromMilliseconds(1),
            scheduled =>
            {
                if (++attempts == 1)
                    return Task.FromResult(false);

                if (stopped)
                    throw new InvalidOperationException("The scheduler has stopped.");

                Assert.False(scheduled.ExecuteQuantum(1, TimeSpan.Zero));
                return Task.FromResult(true);
            });

        Assert.False(match.ExecuteQuantum(1, TimeSpan.Zero));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => match.Completion.WaitAsync(ServerQueueTests.Timeout));
        Assert.Contains(stopped ? "scheduler has stopped" : "turn limit", error.Message);
        Assert.Equal(2, attempts);
    }

    [Fact]
    public async Task FullWorkerInboxRejectsSchedulingAndAllowsARetry()
    {
        using var server = new BattleServer(workerCount: 1, inboxCapacity: 1);
        var (lobby, battle) = CreateMatch(ValidFireProgram, ValidRotateProgram);
        using var observer = new BlockingObserver();
        const int networkId = 100;
        const string rule = "Collisions.Ship.WaitForScheduleTest";
        server.AddGame(networkId, new BattleConfig
        {
            InitialShips = [new(10, 1, new(1, 1), 0, 10), new(20, 2, new(1, 1), 0, 10)],
            ShipCollisionRuleKey = rule,
            CollisionStrategies = new Dictionary<string, Func<IReadOnlyList<Ship>, ICommand>>
            {
                [rule] = _ => new ActionCommand(observer.Block)
            }
        }, 1, 2);

        await server.Receive(ServerQueueTests.Packet(networkId, 1, 0));
        await server.Receive(ServerQueueTests.Packet(networkId, 2, 0));
        Task<OrdersReceipt>? queued = null;
        try
        {
            await observer.Entered.Task.WaitAsync(ServerQueueTests.Timeout);
            queued = server.Receive(ServerQueueTests.Packet(networkId, 1, 1));
            Assert.False(queued.IsCompleted);
            var error = await Assert.ThrowsAsync<InvalidOperationException>(
                () => server.RunMatchedBattleAsync(lobby, battle.BattleId));
            Assert.Contains("inbox is full", error.Message);
            Assert.Equal(AssignedBattleState.Assigned, lobby.GetBattle(battle.BattleId).State);
        }
        finally
        {
            observer.Release();
        }

        Assert.Equal("accepted", (await queued!.WaitAsync(ServerQueueTests.Timeout)).Status);
        Assert.Equal(battle.Player1Id, (await server.RunMatchedBattleAsync(lobby, battle.BattleId)).WinnerPlayerId);
    }

    private static (SpaceBattleServer Lobby, AssignedBattleInfo Battle) CreateMatch(string firstSource, string secondSource)
    {
        var lobby = new SpaceBattleServer();
        lobby.RegisterRuleSet(CreateDuelRule("duel"));
        var first = lobby.Login(lobby.RegisterPlayer("first", "pw").Login, "pw");
        var second = lobby.Login(lobby.RegisterPlayer("second", "pw").Login, "pw");

        Admit(first, firstSource);
        Admit(second, secondSource);
        return (lobby, Assert.IsType<AssignedBattleInfo>(lobby.RunMatchmaking().Battle));

        void Admit(AuthSession session, string source)
        {
            var version = lobby.UploadProgram(session, CSharpProgramRuntime.DefaultLanguage, source);
            Assert.Equal(ProgramStatus.Admitted, version.Status);
            lobby.SelectRules(session, ["duel"]);
            lobby.ActivateParticipation(session, version.VersionId);
        }
    }

    private sealed class BlockingObserver : IBattleObserver, IDisposable
    {
        private readonly ManualResetEventSlim release = new();

        internal TaskCompletionSource Entered { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public void OnUpdate(BattleUpdate update) => Block();

        internal void Block()
        {
            Entered.TrySetResult();
            Assert.True(release.Wait(ServerQueueTests.Timeout));
        }

        internal void Release() => release.Set();

        public void Dispose() => release.Dispose();
    }
}
