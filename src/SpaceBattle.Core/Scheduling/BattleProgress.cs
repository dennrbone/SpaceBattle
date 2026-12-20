using System.Text.Json.Serialization;

namespace SpaceBattle.Core;

// The accumulated history lives in the checkpoint and earlier records. A record carries
// the mutable simulation state, new events and at most one newly accepted packet.
internal sealed record BattleProgress(BattleFrame? Frame, int EventOffset, int? OpenStep, int RemainingTicks,
    int[] RepliedPlayers, BattleSnapshotRequest? OpenedRequest, BattleEndReason? EndReason, int CompletedStep,
    TimeSpan? WaitRemaining, int MailboxCount, int IncomingCount, PacketState? AcceptedPacket,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] BattleScopeState? Scope = null)
{
    internal GameState Apply(GameState previous)
    {
        GameState.Require(EventOffset == previous.Battle.Events.Length && RepliedPlayers is not null &&
            (Frame is null || Frame.Events is not null && Frame.Step >= previous.Battle.Step),
            "Progress does not follow the saved battle.");
        GameState.Require(previous.EndReason is null || EndReason == previous.EndReason, "A finished game cannot reopen.");

        var accepted = previous.Accepted;
        if (AcceptedPacket is { } packet)
        {
            GameState.Require(previous.EndReason is null && previous.OpenRequest?.Snapshot.Step == packet.ReplyToStep &&
                packet.ReplyToStep == OpenStep && OpenedRequest is null && IncomingCount > 0,
                "Admission does not follow the saved request.");
            accepted = [.. accepted, packet];
        }
        GameState.Require(MailboxCount >= 0 && IncomingCount >= 0 &&
            (long)MailboxCount + IncomingCount <= accepted.Length, "Invalid progress queues.");
        var incomingStart = accepted.Length - IncomingCount;
        var open = EndReason.HasValue || OpenStep is null ? null : previous.OpenRequest;
        var published = previous.Cycle.PublishedSteps;
        if (OpenedRequest is { } request)
        {
            GameState.Require(request.Snapshot is not null && OpenStep == request.Snapshot.Step && !EndReason.HasValue &&
                request.Snapshot.Step > published.LastOrDefault(-1), "Invalid published request in progress.");
            published = [.. published, request.Snapshot.Step];
            open = request;
        }

        var battle = Frame is { } frame ? frame.Apply(previous.Battle, [.. previous.Battle.Events, .. frame.Events]) : previous.Battle;
        if (Scope is not null)
            battle = battle with { Scope = Scope };
        return previous with
        {
            Battle = battle,
            Cycle = new BattleCycleState(published, OpenStep, RemainingTicks, RepliedPlayers),
            OpenRequest = open,
            EndReason = EndReason,
            CompletedStep = CompletedStep,
            WaitRemaining = WaitRemaining,
            Accepted = accepted,
            Mailbox = accepted[(incomingStart - MailboxCount)..incomingStart],
            Incoming = accepted[incomingStart..]
        };
    }
}

internal sealed record BattleFrame(int Step, BattleStatus Status, int? WinnerPlayerId, int NextObjectId,
    int MeteoriteSpawnIndex, ShipState[] Ships, RocketState[] Rockets, MeteoriteState[] Meteorites,
    OrderState[] Orders, BattleEvent[] Events,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CommandQueueState? CommandQueue = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] TransactionState? Transactions = null)
{
    internal BattleState Apply(BattleState previous, BattleEvent[] history)
    {
        var transactions = previous.Transactions;
        if (Transactions is { } delta)
        {
            GameState.Require(delta.ChangeLog is not null, "Invalid transaction progress.");
            var merged = previous.Transactions is { ChangeLog: { Length: > 0 } existing }
                ? [.. existing, .. delta.ChangeLog!]
                : delta.ChangeLog!;
            var limit = previous.Config.MaxTransactionLogEntries;
            if (merged.Length > limit)
                merged = merged[^limit..];
            transactions = new TransactionState(delta.LastTransactionId, delta.CommitSequence, merged);
        }

        return previous with
        {
            Step = Step,
            Status = Status,
            WinnerPlayerId = WinnerPlayerId,
            NextObjectId = NextObjectId,
            MeteoriteSpawnIndex = MeteoriteSpawnIndex,
            Ships = Ships,
            Rockets = Rockets,
            Meteorites = Meteorites,
            Orders = Orders,
            Events = history,
            CommandQueue = CommandQueue ?? previous.CommandQueue,
            Transactions = transactions
        };
    }
}
