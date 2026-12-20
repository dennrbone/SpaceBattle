namespace SpaceBattle.Core;

internal static class OrderParameters
{
    internal static Dictionary<string, object> Write(OrderDefinition definition, BattleOrder order)
    {
        var values = new Dictionary<string, object>(StringComparer.Ordinal)
        {
            ["playerId"] = order.PlayerId,
            ["shipId"] = order.ShipId
        };
        definition.WriteParameters(order, values);
        return values;
    }

    internal static BattleOrder Read(BattleScope scope, string key, Dictionary<string, object>? values)
    {
        var kind = key["Orders.".Length..];
        GameState.Require(scope.Orders.TryGetValue(kind, out var definition), $"Unknown order '{key}'.");
        GameState.Require(values is not null, $"Missing order parameters for '{key}'.");
        var order = new BattleOrder(TakeInt(values, "playerId"), TakeInt(values, "shipId"), kind);
        order = definition.ReadParameters(order, values);
        GameState.Require(values.Count == 0 && definition.Accepts(order), $"Invalid parameters for '{key}'.");
        return order;
    }

    internal static int TakeInt(Dictionary<string, object> values, string name)
    {
        GameState.Require(values.Remove(name, out var value) && value is int, $"Missing or invalid '{name}'.");
        return (int)value;
    }

    internal static string? TakeOptionalJson(Dictionary<string, object> values)
    {
        values.Remove("parameters", out var value);
        GameState.Require(value is null or string, "Invalid order parameters.");
        return (string?)value;
    }
}
