namespace SpaceBattle.Core;

public sealed record BattleSnapshotRequest(int BattleId, int Player1Id, int Player2Id, BattleSnapshot Snapshot);

public interface IBattleSnapshotSink
{
    /// <summary>
    /// Enqueues one request for delivery to both recipients. Commit the entire request before returning.
    /// Do not wait for space, send over the network, or invoke agents or the scheduler inline.
    /// Throw before enqueueing if the request cannot be published.
    /// </summary>
    void Enqueue(BattleSnapshotRequest request);
}
