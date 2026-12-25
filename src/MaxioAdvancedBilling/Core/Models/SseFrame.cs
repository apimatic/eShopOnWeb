using System;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MaxioAdvancedBilling.Core.Models;

internal readonly record struct SseFrame
{
    [JsonPropertyName("event")] public required string Event { get; init; }

    [JsonPropertyName("data")]
    [JsonConverter(typeof(SseFrameDataConverter))]
    public required byte[] Data { get; init; }
}

file sealed class SseFrameDataConverter : JsonConverter<byte[]>
{
    public override byte[] Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) =>
        throw new NotSupportedException();

    public override void Write(Utf8JsonWriter writer, byte[] value, JsonSerializerOptions options)
    {
        if (value.Length == 0)
            writer.WriteNullValue();
        else
            writer.WriteRawValue(value);
    }
}
