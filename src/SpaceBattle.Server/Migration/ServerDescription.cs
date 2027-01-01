using SpaceBattle.Core;

namespace SpaceBattle.Server;

// Only these scalar settings may leave the host. A transferred game keeps its own queue and timeout.
internal sealed record ServerDescription(int Version, int NodeId, int Workers, int IncomingCapacity,
    int ReplyTimeoutMs, int SnapshotVersion)
{
    internal const int CurrentVersion = 1;

    internal static ServerDescription Create(int node, int workers, int capacity, TimeSpan? timeout) =>
        new(CurrentVersion, node, workers, capacity, (int)(timeout?.TotalMilliseconds ?? Timeout.Infinite),
            GameState.CurrentVersion);

    internal void Validate(int expectedNode)
    {
        if (Version != CurrentVersion)
            throw new InvalidDataException("Unsupported server description version.");
        if (NodeId != expectedNode || NodeId is < 0 or > MigrationOptions.MaxNodeId)
            throw new InvalidDataException("Server description does not match the node ID.");
        if (Workers <= 0 || IncomingCapacity <= 0 || ReplyTimeoutMs is < Timeout.Infinite or 0)
            throw new InvalidDataException("Invalid workers, queue capacity or reply timeout in server description.");
        if (SnapshotVersion != GameState.CurrentVersion)
            throw new InvalidDataException("Incompatible snapshot version in server description.");
    }
}
