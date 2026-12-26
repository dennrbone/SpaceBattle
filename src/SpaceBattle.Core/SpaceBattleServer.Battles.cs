namespace SpaceBattle.Core;

public sealed partial class SpaceBattleServer
{
    public AssignedBattleInfo GetBattle(int battleId) => battles[battleId].ToInfo();

    public IReadOnlyList<AssignedBattleInfo> GetPlayerBattles(int playerId) =>
        battles.Values
            .Where(battle => battle.Player1Id == playerId || battle.Player2Id == playerId)
            .OrderBy(battle => battle.BattleId)
            .Select(battle => battle.ToInfo())
            .ToArray();

    public BattleSnapshot StartBattle(int battleId)
    {
        var host = battles[battleId];
        if (host.State != AssignedBattleState.Assigned)
            throw new InvalidOperationException("Battle has already been started.");

        var player1Launch = runtime.Launch(host.Player1Version.Language, host.Player1Version.SourceCode);
        if (!player1Launch.Succeeded)
            throw new InvalidOperationException($"Failed to start player 1 program: {string.Join("; ", player1Launch.Errors)}");

        var player2Launch = runtime.Launch(host.Player2Version.Language, host.Player2Version.SourceCode);
        if (!player2Launch.Succeeded)
        {
            player1Launch.Session!.Dispose();
            throw new InvalidOperationException($"Failed to start player 2 program: {string.Join("; ", player2Launch.Errors)}");
        }

        var battle = new Battle(host.PinnedConfig);
        host.Start(battle, player1Launch.Session!, player2Launch.Session!);
        return battle.GetSnapshot();
    }

    public BattleSubscription SubscribeToBattle(int battleId, IBattleObserver observer)
    {
        ArgumentNullException.ThrowIfNull(observer);
        var host = battles[battleId];
        if (host.Battle is null)
            throw new InvalidOperationException("Battle must be started before observing.");

        host.Observers.Add(observer);
        return new BattleSubscription(battleId, host.Battle.GetSnapshot(), host.Battle.Events.TakeLast(60).ToArray(),
            () => host.Observers.Remove(observer));
    }

    public BattleStepResult ExecuteBattleTurn(int battleId)
    {
        var host = battles[battleId];
        if (host.State != AssignedBattleState.Running)
            throw new InvalidOperationException("Battle is not currently running.");

        var battle = host.Battle!;
        var eventCursor = battle.Events.Count;
        var snapshot = battle.GetSnapshot();

        SubmitProgramOrders(host, battle, host.Player1Id, host.Player1Session!, snapshot);
        SubmitProgramOrders(host, battle, host.Player2Id, host.Player2Session!, snapshot);

        while (battle.ProcessNextCommand() is { } outcome)
        {
            if (outcome.Succeeded)
                host.ExecutedOrders++;
            else
                host.RejectedOrders++;
        }

        var stepResult = battle.AdvanceStep();
        NotifyObservers(host, eventCursor);

        if (battle.Status != BattleStatus.InProgress)
            CompleteBattle(battleId);

        return stepResult;
    }

    public BattleResultRecord RunBattleToCompletion(int battleId, int maxTurns = 100)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTurns);
        var host = battles[battleId];
        for (var turn = 0; turn < maxTurns && host.State == AssignedBattleState.Running; turn++)
            ExecuteBattleTurn(battleId);

        return CompleteBattle(battleId);
    }

    private static void SubmitProgramOrders(
        BattleHost host,
        Battle battle,
        int playerId,
        IPlayerProgramSession session,
        BattleSnapshot snapshot)
    {
        IReadOnlyList<BattleOrder>? decided;
        try
        {
            decided = session.DecideOrders(playerId, snapshot);
        }
        catch
        {
            host.RejectedOrders++;
            return;
        }

        if (decided is null)
        {
            host.RejectedOrders++;
            return;
        }

        foreach (var order in decided)
        {
            if (order.PlayerId == playerId)
                battle.Submit(order);
            else
                host.RejectedOrders++;
        }
    }

    private static void NotifyObservers(BattleHost host, int previousEventCount)
    {
        if (host.Observers.Count == 0)
            return;

        var battle = host.Battle!;
        var newEvents = battle.Events.Skip(previousEventCount).ToArray();
        var update = new BattleUpdate(host.BattleId, battle.GetSnapshot(), newEvents);
        foreach (var observer in host.Observers.ToArray())
            observer.OnUpdate(update);
    }

    private sealed class BattleHost(
        int battleId,
        string ruleSetId,
        BattleConfig pinnedConfig,
        int player1Id,
        ProgramVersion player1Version,
        int player2Id,
        ProgramVersion player2Version)
    {
        public int BattleId { get; } = battleId;
        public string RuleSetId { get; } = ruleSetId;
        public BattleConfig PinnedConfig { get; } = pinnedConfig;
        public int Player1Id { get; } = player1Id;
        public ProgramVersion Player1Version { get; } = player1Version;
        public int Player2Id { get; } = player2Id;
        public ProgramVersion Player2Version { get; } = player2Version;
        public AssignedBattleState State { get; private set; } = AssignedBattleState.Assigned;
        public Battle? Battle { get; private set; }
        public IPlayerProgramSession? Player1Session { get; private set; }
        public IPlayerProgramSession? Player2Session { get; private set; }
        public List<IBattleObserver> Observers { get; } = [];
        public int ExecutedOrders { get; set; }
        public int RejectedOrders { get; set; }

        public void Start(Battle battle, IPlayerProgramSession player1Session, IPlayerProgramSession player2Session)
        {
            Battle = battle;
            Player1Session = player1Session;
            Player2Session = player2Session;
            State = AssignedBattleState.Running;
        }

        public void Finish()
        {
            Player1Session!.Dispose();
            Player2Session!.Dispose();
            State = AssignedBattleState.Completed;
        }

        public AssignedBattleInfo ToInfo() => new(
            BattleId,
            RuleSetId,
            Player1Id,
            Player1Version.VersionId,
            Player2Id,
            Player2Version.VersionId,
            State);
    }
}
