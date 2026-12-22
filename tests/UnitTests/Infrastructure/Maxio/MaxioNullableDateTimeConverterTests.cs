using System;
using System.Text.Json;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Xunit;

namespace Microsoft.eShopWeb.UnitTests.Infrastructure.Maxio;

public class MaxioNullableDateTimeConverterTests
{
    private static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new MaxioNullableDateTimeConverter() }
    };

    private sealed class Payload
    {
        public DateTime? Value { get; set; }
    }

    [Fact]
    public void Reads_OffsetTimestamp_AsUtc()
    {
        // Maxio returns timestamps with a UTC offset, e.g. "2021-03-29T07:47:00-04:00".
        var payload = JsonSerializer.Deserialize<Payload>("""{"Value":"2021-03-29T07:47:00-04:00"}""", Options);

        Assert.NotNull(payload!.Value);
        Assert.Equal(DateTimeKind.Utc, payload.Value!.Value.Kind);
        Assert.Equal(new DateTime(2021, 3, 29, 11, 47, 0, DateTimeKind.Utc), payload.Value);
    }

    [Fact]
    public void Reads_Null_AsNull()
    {
        var payload = JsonSerializer.Deserialize<Payload>("""{"Value":null}""", Options);

        Assert.Null(payload!.Value);
    }

    [Fact]
    public void Reads_EmptyString_AsNull()
    {
        // Some Maxio endpoints emit "" instead of null for absent dates.
        var payload = JsonSerializer.Deserialize<Payload>("""{"Value":""}""", Options);

        Assert.Null(payload!.Value);
    }

    [Fact]
    public void Reads_WhitespaceString_AsNull()
    {
        var payload = JsonSerializer.Deserialize<Payload>("""{"Value":"   "}""", Options);

        Assert.Null(payload!.Value);
    }
}