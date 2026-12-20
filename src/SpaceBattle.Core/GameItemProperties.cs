using System.Collections.Frozen;

namespace SpaceBattle.Core;

// Only fields already represented by the typed snapshot belong here. Extension keys are data.
internal sealed class GameItemProperties
{
    private static readonly string[] Moving = [nameof(ShipState.Position), nameof(ShipState.Direction), nameof(ShipState.Speed)];
    internal static readonly GameItemProperties Ship = new(
        [.. Moving, nameof(ShipState.PlayerId), nameof(ShipState.Fuel), nameof(ShipState.Rockets),
            nameof(ShipState.BaseDirection), nameof(ShipState.DirectionStep), nameof(ShipState.PendingRocket)],
        [nameof(ShipState.IsActive), nameof(ShipState.IsTanker)]);
    internal static readonly GameItemProperties Rocket = new(Moving, [nameof(RocketState.OwnerPlayerId)]);
    internal static readonly GameItemProperties Meteorite = new(Moving, []);

    private readonly FrozenSet<string> stored;
    private readonly FrozenSet<string> reserved;

    private GameItemProperties(string[] fields, string[] metadata)
    {
        stored = fields.ToFrozenSet(StringComparer.Ordinal);
        reserved = fields.Concat(metadata).Append(nameof(ShipState.Id)).Append(nameof(ShipSnapshot.Velocity))
            .Append(nameof(ShipState.Properties)).ToFrozenSet(StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsReserved(string key) => Ship.reserved.Contains(key) || Rocket.reserved.Contains(key);

    internal Dictionary<string, SerializedValue>? Capture(IGameItem item, BattleScope scope)
    {
        Dictionary<string, SerializedValue>? result = null;
        var source = (GameItem)item;
        foreach (var key in source.PropertyKeys)
        {
            if (stored.Contains(key) || scope.IsTransientProperty(key))
                continue;
            result ??= new(StringComparer.OrdinalIgnoreCase);
            ValidateKey(key, result.ContainsKey(key));
            result.Add(key, SerializedValue.FromProperty(scope, key, source.GetValue(key)));
        }
        return result;
    }

    internal void Restore(IGameItem item, BattleScope scope, Dictionary<string, SerializedValue>? properties)
    {
        if (properties is null)
            return;
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in properties)
        {
            ValidateKey(key, !seen.Add(key));
            GameState.Require(value is not null, $"Missing value for property '{key}'.");
            item.SetValue(key, value.ToProperty(scope, key));
        }
    }

    private void ValidateKey(string key, bool duplicate) =>
        GameState.Require(!string.IsNullOrWhiteSpace(key) && !reserved.Contains(key) && !duplicate,
            $"Invalid, reserved or duplicate GameItem property '{key}'.");
}
