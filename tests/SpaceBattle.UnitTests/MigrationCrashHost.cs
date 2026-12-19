using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using SpaceBattle.Core;
using SpaceBattle.Server;

namespace SpaceBattle.UnitTests;

// The test process starts this same application in a child with a gate just before the WebSocket sink.
internal static class MigrationCrashHost
{
    public static Task Main(string[] args) =>
        Program.Build(args[1..], null, sink => new PublicationGate(sink, args[0])).RunAsync();

    private sealed class PublicationGate(IBattleSnapshotSink sink, string marker) : IBattleSnapshotSink
    {
        public void Enqueue(BattleSnapshotRequest request)
        {
            if (request.Snapshot.Step > 0)
            {
                File.WriteAllText(marker + ".tmp", JsonSerializer.Serialize(request.Snapshot, GameState.Json));
                File.Move(marker + ".tmp", marker);
                using var pause = new ManualResetEventSlim();
                pause.Wait(TimeSpan.FromSeconds(30));
            }
            sink.Enqueue(request);
        }
    }
}
