using System;
using System.Text.Json;
using System.Text.Json.Serialization;
using MaxioAdvancedBilling.Core.Extensions;

namespace MaxioAdvancedBilling.Core.Converters;

internal sealed class DateOnlyDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String || reader.GetString() is not { } text)
            throw new JsonException($"Expected a JSON string in yyyy-MM-dd format, got {reader.TokenType}.");

        return DateTimeOffset.TryFromDate(text, out var value)
            ? value
            : throw new JsonException($"'{text}' is not a yyyy-MM-dd date.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options) =>
        writer.WriteStringValue(value.ToDate());
}
