using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;

namespace MaxioAdvancedBilling.Core.Converters;

internal sealed class UnixDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        long? seconds = reader.TokenType switch
        {
            JsonTokenType.Number => reader.TryGetInt64(out var number) ? number : null,
            JsonTokenType.String => reader.GetString() is { } text
                && long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
                    ? parsed
                    : null,
            _ => throw new JsonException($"Expected a Unix timestamp in seconds as a Number or String, got {reader.TokenType}."),
        };

        return seconds is { } whole && DateTimeOffset.TryFromUnixTimeSeconds(whole, out var value)
            ? value
            : throw new JsonException("Expected a Unix timestamp in whole seconds within the DateTimeOffset range.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteNumberValue(value.ToUnixTimeSeconds());
}
