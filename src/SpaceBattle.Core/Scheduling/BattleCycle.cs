namespace SpaceBattle.Core;

internal sealed class BattleCycle(Battle battle)
{
    private const int WaitingTicks = 10;
    private readonly HashSet<int> publishedSteps = [];
    private readonly HashSet<int> repliedPlayers = [];
    private int lastPublishedStep = -1;

    public Battle Battle { get; } = battle;
    public int? OpenStep { get; private set; }
    public int RemainingTicks { get; private set; }
    public bool BothReplied => repliedPlayers.Count == 2;
    public bool IsReady => OpenStep is null || RemainingTicks > 0 || BothReplied;

    public ReplyReceipt CheckStep(int step)
    {
        if (OpenStep == step)
            return ReplyReceipt.Accepted;
        if (publishedSteps.Contains(step))
            return ReplyReceipt.ClosedGeneration;
        return step > lastPublishedStep ? ReplyReceipt.NotPublished : ReplyReceipt.UnknownGeneration;
    }

    public bool HasReplied(int playerId) => repliedPlayers.Contains(playerId);

    public void RecordReply(int playerId) => repliedPlayers.Add(playerId);

    public void Open(int step)
    {
        publishedSteps.Add(step);
        lastPublishedStep = step;
        OpenStep = step;
        RemainingTicks = WaitingTicks;
        repliedPlayers.Clear();
    }

    public void Execute(BattleOrder[][] packets, bool advance)
    {
        foreach (var packet in packets)
        {
            foreach (var order in packet)
            {
                Battle.Submit(order);
                Battle.ProcessNextCommand();
            }
        }

        if (advance)
            Battle.AdvanceStep();
    }

    public void FinishQuantum(bool advanced, bool close)
    {
        if (advanced)
            RemainingTicks--;
        if (close)
            OpenStep = null;
    }
}
