using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioCreateCustomer
{
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string Reference { get; init; } = string.Empty;
}

public sealed class MaxioProduct
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("name")]
    public string Name { get; init; } = string.Empty;

    [JsonPropertyName("handle")]
    public string? Handle { get; init; }

    [JsonPropertyName("description")]
    public string? Description { get; init; }

    [JsonPropertyName("price_in_cents")]
    public long? PriceInCents { get; init; }

    [JsonPropertyName("interval")]
    public int? Interval { get; init; }

    [JsonPropertyName("interval_unit")]
    public string? IntervalUnit { get; init; }

    [JsonPropertyName("trial_interval")]
    public int? TrialInterval { get; init; }

    [JsonPropertyName("archived_at")]
    public DateTimeOffset? ArchivedAt { get; init; }

    [JsonPropertyName("require_credit_card")]
    public bool RequireCreditCard { get; init; }

    [JsonPropertyName("product_family")]
    public MaxioProductFamily? ProductFamily { get; init; }
}

public sealed class MaxioProductFamily
{
    [JsonPropertyName("handle")]
    public string? Handle { get; init; }
}

public sealed class MaxioCustomer
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }
}

public sealed class MaxioSubscription
{
    [JsonPropertyName("id")]
    public int Id { get; init; }

    [JsonPropertyName("state")]
    public string? State { get; init; }

    [JsonPropertyName("product_price_in_cents")]
    public long? ProductPriceInCents { get; init; }

    [JsonPropertyName("current_period_ends_at")]
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }

    [JsonPropertyName("next_assessment_at")]
    public DateTimeOffset? NextAssessmentAt { get; init; }

    [JsonPropertyName("reference")]
    public string? Reference { get; init; }

    [JsonPropertyName("product")]
    public MaxioProduct? Product { get; init; }
}

public sealed class MaxioSite
{
    [JsonPropertyName("currency")]
    public string? Currency { get; init; }

    [JsonPropertyName("test")]
    public bool Test { get; init; }
}
