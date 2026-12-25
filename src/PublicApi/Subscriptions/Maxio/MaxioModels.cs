using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions.Maxio;

public sealed record MaxioProduct
{
    [JsonPropertyName("id"), JsonRequired] public int Id { get; init; }
    [JsonPropertyName("handle")] public string? Handle { get; init; }
    [JsonPropertyName("name"), JsonRequired] public string? Name { get; init; }
    [JsonPropertyName("price_in_cents"), JsonRequired] public long PriceInCents { get; init; }
    [JsonPropertyName("interval"), JsonRequired] public int Interval { get; init; }
    [JsonPropertyName("interval_unit"), JsonRequired] public string? IntervalUnit { get; init; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; init; }
    [JsonPropertyName("require_credit_card")] public bool? RequireCreditCard { get; init; }
    // Supplied by the documented Site response, not by the Product schema.
    [JsonIgnore] public string? Currency { get; init; }
}

public sealed record MaxioCustomer
{
    [JsonPropertyName("id"), JsonRequired] public int Id { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
}

// Subscription products can omit catalog pricing and can be null on component-only subscriptions.
public sealed record MaxioSubscriptionProduct
{
    [JsonPropertyName("id"), JsonRequired] public int Id { get; init; }
    [JsonPropertyName("name"), JsonRequired] public string? Name { get; init; }
    [JsonPropertyName("handle")] public string? Handle { get; init; }
}

public sealed record MaxioSubscription
{
    [JsonPropertyName("id"), JsonRequired] public int Id { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
    [JsonPropertyName("state"), JsonRequired] public string? State { get; init; }
    [JsonPropertyName("product_price_in_cents")] public long? ProductPriceInCents { get; init; }
    [JsonPropertyName("currency")] public string? Currency { get; init; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; init; }
    [JsonPropertyName("product")] public MaxioSubscriptionProduct? Product { get; init; }
    [JsonPropertyName("customer"), JsonRequired] public MaxioCustomer? Customer { get; init; }
}
