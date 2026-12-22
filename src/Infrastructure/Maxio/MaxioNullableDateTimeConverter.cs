using System;

using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>
/// Reads Maxio timestamp fields tolerantly. The Maxio API documents <c>date-time</c>
/// strings with a UTC offset (e.g. <c>2021-03-29T07:47:00-04:00</c>), but some
/// endpoints have been observed to emit empty strings instead of nulls for absent
/// dates. Empty/whitespace values therefore deserialize to <c>null</c>; any other
/// value is parsed as an offset-aware timestamp and normalized to UTC.
/// Write support is not needed (the client only reads Maxio payloads).
/// </summary>
[ExcludeFromCodeCoverage]
public sealed class MaxioNullableDateTimeConverter : JsonConverter<DateTime?>
{
    public override DateTime? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        switch (reader.TokenType)
        {
            case JsonTokenType.Null:
                return null;

            case JsonTokenType.String:
                var value = reader.GetString();
                if (string.IsNullOrWhiteSpace(value))
                {
                    return null;
                }

                if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var DateTimeOffsetValue))
                {
                    return DateTimeOffsetValue.UtcDateTime;
                }

                if (DateTime.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.None, out var dateTimeValue))
                {
                    return DateTime.SpecifyKind(dateTimeValue, DateTimeKind.Utc);
                }

                return null;

            default:
                reader.Skip();
                return null;
        }
    }

    public override void Write(Utf8JsonWriter writer, DateTime? value, JsonSerializerOptions options)
    {
        throw new NotSupportedException("The Maxio client only deserializes timestamps; it never writes them.");
    }
}