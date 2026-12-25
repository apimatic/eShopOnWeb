using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

// Provider transport models are intentionally kept separate from the public API contract.
internal sealed record MaxioSiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(string Currency,
    [property: JsonPropertyName("relationship_invoicing_enabled")] bool RelationshipInvoicingEnabled);
internal sealed record MaxioProductEnvelope(MaxioProduct Product);

internal sealed record MaxioProduct(
    string Handle,
    string Name,
    string? Description,
    [property: JsonPropertyName("price_in_cents")] long? PriceInCents,
    int? Interval,
    [property: JsonPropertyName("interval_unit")] string? IntervalUnit,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt,
    [property: JsonPropertyName("require_credit_card")] bool? RequireCreditCard);

internal sealed record MaxioCustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);

internal sealed record MaxioSubscription(
    long Id,
    string State,
    string Currency,
    MaxioProduct? Product,
    MaxioCustomer Customer,
    string? Reference,
    [property: JsonPropertyName("product_price_in_cents")] long? ProductPriceInCents,
    [property: JsonPropertyName("current_period_ends_at")] DateTimeOffset? CurrentPeriodEndsAt,
    [property: JsonPropertyName("next_assessment_at")] DateTimeOffset? NextAssessmentAt);
