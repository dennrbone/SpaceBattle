using System.Text.Json;
using System.Text.Json.Serialization;
using SpaceBattle.Core;

namespace SpaceBattle.Server;

internal sealed record PacketCheckpoint(int PlayerId, int ReplyToStep, Guid MessageId, OrderCommand[] Orders, bool Pending);
internal sealed record GameCheckpoint(int GameId, int FirstPlayerId, int SecondPlayerId, BattleCheckpoint Battle, PacketCheckpoint[] Packets);

internal sealed class SnapshotStore(string path)
{
    private const int Version = 1;
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        Converters = { new JsonStringEnumConverter(allowIntegerValues: false) }
    };

    private readonly string path = Path.GetFullPath(path);

    internal async Task<GameCheckpoint[]?> LoadAsync(CancellationToken token = default)
    {
        if (!File.Exists(path))
            return null;

        await using var stream = File.OpenRead(path);
        var saved = await JsonSerializer.DeserializeAsync<SnapshotFile>(stream, Json, token);
        if (saved?.Version != Version || saved.Games is null)
            throw new InvalidDataException("Unsupported or incomplete server snapshot.");

        return saved.Games;
    }

    internal async Task SaveAsync(GameCheckpoint[] saved)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var temporary = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            await using (var stream = File.Open(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, new SnapshotFile(Version, saved), Json);

            File.Move(temporary, path, overwrite: true);
        }
        finally
        {
            File.Delete(temporary);
        }
    }

    private sealed record SnapshotFile(int Version, GameCheckpoint[] Games);
}
