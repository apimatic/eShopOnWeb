using System;
using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Billing API identifiers are integers today but are not guaranteed to stay that way.
/// Reading them as strings keeps the integration resilient if Maxio changes the type.
/// </summary>
public sealed class FlexibleStringConverter : JsonConverter<string?>
{
    public override string? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
        => reader.TokenType switch
        {
            JsonTokenType.String => reader.GetString(),
            JsonTokenType.Number => reader.GetInt64().ToString(CultureInfo.InvariantCulture),
            JsonTokenType.Null => null,
            _ => throw new JsonException($"Unexpected token {reader.TokenType} for an identifier.")
        };

    public override void Write(Utf8JsonWriter writer, string? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
        }
        else
        {
            writer.WriteStringValue(value);
        }
    }
}

/// <summary>A product (plan) as returned by the Billing API.</summary>
public sealed class MaxioProduct
{
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Id { get; set; }

    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public string? ProductPricePointName { get; set; }
    public string? ProductPricePointHandle { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
    public string? ArchivedAt { get; set; }
}

/// <summary>A customer as returned by the Billing API.</summary>
public sealed class MaxioCustomer
{
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Id { get; set; }

    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Reference { get; set; }
}

/// <summary>A subscription as returned by the Billing API.</summary>
public sealed class MaxioSubscription
{
    [JsonConverter(typeof(FlexibleStringConverter))]
    public string? Id { get; set; }

    public string? State { get; set; }
    public string? Reference { get; set; }
    public long? ProductPriceInCents { get; set; }
    public string? CurrentPeriodEndsAt { get; set; }
    public string? NextAssessmentAt { get; set; }
    public string? CreatedAt { get; set; }
    public MaxioCustomer? Customer { get; set; }
    public MaxioProduct? Product { get; set; }
}

public sealed class ProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

public sealed class CustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

public sealed class SubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Values used to create a Maxio customer.</summary>
public sealed record MaxioCustomerCreate(string FirstName, string LastName, string Email, string Reference);
