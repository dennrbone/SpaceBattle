using System.Text.Json;
using System.Text.Json.Serialization;

namespace SpaceBattle.Core;

/// <summary>Preserves the spelling on the wire and uses the order catalog's equality semantics.</summary>
[JsonConverter(typeof(OrderIdentifierConverter))]
public readonly record struct OrderIdentifier(string? Value)
{
    public static implicit operator OrderIdentifier(string? value) => new(value);

    public static implicit operator OrderIdentifier(BattleOrderKind kind) =>
        new(Enum.GetName(kind) ?? throw new ArgumentOutOfRangeException(nameof(kind)));

    public BattleOrderKind? StandardKind =>
        Enum.TryParse<BattleOrderKind>(Value, ignoreCase: true, out var kind) &&
        StringComparer.OrdinalIgnoreCase.Equals(Value, Enum.GetName(kind)) ? kind : null;

    public bool Equals(OrderIdentifier other) => StringComparer.OrdinalIgnoreCase.Equals(Value, other.Value);
    public override int GetHashCode() => Value is null ? 0 : StringComparer.OrdinalIgnoreCase.GetHashCode(Value);
    public override string ToString() => Value ?? string.Empty;
}

internal sealed class OrderIdentifierConverter : JsonConverter<OrderIdentifier>
{
    public override OrderIdentifier Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        new(reader.GetString());

    public override void Write(Utf8JsonWriter writer, OrderIdentifier value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.Value);
}
