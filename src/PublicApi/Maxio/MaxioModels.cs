using System;
using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

/// <summary>
/// JSON converter for Maxio timestamps. The Billing API emits both ISO-8601
/// ("2026-12-09T21:22:08+05:00") and space-separated ("2016-11-04 17:06:43 -0400") formats.
/// </summary>
public class MaxioDateTimeOffsetConverter : JsonConverter<DateTimeOffset>
{
    public override DateTimeOffset Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
        {
            return default;
        }

        var value = reader.GetString();
        if (string.IsNullOrWhiteSpace(value))
        {
            return default;
        }

        if (DateTimeOffset.TryParse(value, System.Globalization.CultureInfo.InvariantCulture,
                System.Globalization.DateTimeStyles.None, out var parsed))
        {
            return parsed;
        }

        throw new JsonException($"Unable to parse Maxio date value '{value}'.");
    }

    public override void Write(Utf8JsonWriter writer, DateTimeOffset value, JsonSerializerOptions options)
    {
        writer.WriteStringValue(value.ToString("yyyy-MM-ddTHH:mm:sszzz", System.Globalization.CultureInfo.InvariantCulture));
    }
}

/// <summary>Product family as embedded in Maxio product payloads.</summary>
public class MaxioProductFamily
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
}

/// <summary>
/// A Maxio Product — a subscribable plan inside a product family.
/// Wire model for the Billing API Product schema.
/// </summary>
public class MaxioProduct
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }

    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? ArchivedAt { get; set; }

    public MaxioProductFamily? ProductFamily { get; set; }

    public bool IsArchived => ArchivedAt.HasValue;
}

/// <summary>Wrapper for a single item of the "list products" response.</summary>
public class MaxioProductEnvelope
{
    public MaxioProduct? Product { get; set; }
}

/// <summary>A Maxio Customer.</summary>
public class MaxioCustomer
{
    public long Id { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? Email { get; set; }
    public string? Reference { get; set; }
    public string? Organization { get; set; }

    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? CreatedAt { get; set; }
}

/// <summary>Request payload for creating a Maxio customer.</summary>
public class MaxioCustomerCreateRequest
{
    public MaxioCustomerCreate? Customer { get; set; }
}

public class MaxioCustomerCreate
{
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;

    /// <summary>
    /// Unique identifier from the calling application (here: the authenticated eShopOnWeb user name).
    /// Maxio enforces uniqueness, which makes customer creation idempotent.
    /// </summary>
    public string? Reference { get; set; }
}

/// <summary>Response envelope for a single customer.</summary>
public class MaxioCustomerEnvelope
{
    public MaxioCustomer? Customer { get; set; }
}

/// <summary>A Maxio Subscription.</summary>
public class MaxioSubscription
{
    public long Id { get; set; }
    public string? State { get; set; }
    public MaxioProduct? Product { get; set; }
    public long? ProductPriceInCents { get; set; }
    public string? Currency { get; set; }
    public long? CustomerId { get; set; }
    public MaxioCustomer? Customer { get; set; }

    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? CreatedAt { get; set; }

    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? ActivatedAt { get; set; }

    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>When the next regularly scheduled charge attempt occurs.</summary>
    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>When payment capture will be (re)tried; tracks current_period_ends_at unless retries are scheduled.</summary>
    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? NextAssessmentAt { get; set; }

    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? ExpiresAt { get; set; }

    [JsonConverter(typeof(MaxioDateTimeOffsetConverter))]
    public DateTimeOffset? CanceledAt { get; set; }
}

/// <summary>Wrapper for a single item of Maxio list responses (e.g. customer subscriptions).</summary>
public class MaxioSubscriptionEnvelope
{
    public MaxioSubscription? Subscription { get; set; }
}

/// <summary>Request payload for creating a subscription.</summary>
public class MaxioSubscriptionCreateRequest
{
    public MaxioSubscriptionCreate? Subscription { get; set; }
}

public class MaxioSubscriptionCreate
{
    /// <summary>Plan handle to subscribe to. Mutually exclusive with ProductId.</summary>
    public string? ProductHandle { get; set; }

    /// <summary>Plan id to subscribe to. Mutually exclusive with ProductHandle.</summary>
    public long? ProductId { get; set; }

    /// <summary>Id of an existing Maxio customer. Mutually exclusive with CustomerReference.</summary>
    public long? CustomerId { get; set; }

    /// <summary>Reference (application user id) of an existing Maxio customer.</summary>
    public string? CustomerReference { get; set; }

    /// <summary>
    /// Optional payment collection method ("automatic", "remittance", "prepaid", "invoice").
    /// Omitted when null so the site default applies.
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }
}

/// <summary>Maxio error response body ({"errors": [...]}).</summary>
public class MaxioErrorList
{
    public List<string>? Errors { get; set; }
}

/// <summary>Maxio terminal subscription states — a subscription in one of these is not "live".</summary>
public static class MaxioSubscriptionStates
{
    public static readonly HashSet<string> Terminal = new(StringComparer.OrdinalIgnoreCase)
    {
        "canceled",
        "expired"
    };

    public static bool IsTerminal(string? state) => state is not null && Terminal.Contains(state);
}