using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio OpenAPI schemas (maxio-spec/maxio/components/schemas) that is used here.

// Product-Response.yaml / Product.yaml
internal sealed record ProductEnvelope(
    [property: JsonPropertyName("product")] ProductContract? Product);

internal sealed record ProductContract
{
    [JsonPropertyName("handle")] public string? Handle { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("price_in_cents")] public long? PriceInCents { get; init; }
    [JsonPropertyName("interval")] public int? Interval { get; init; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; init; }
    [JsonPropertyName("initial_charge_in_cents")] public long? InitialChargeInCents { get; init; }
    [JsonPropertyName("trial_interval")] public int? TrialInterval { get; init; }
    [JsonPropertyName("trial_interval_unit")] public string? TrialIntervalUnit { get; init; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; init; }
}

// Create-Customer-Request.yaml / Create-Customer.yaml
internal sealed record CreateCustomerRequestContract(
    [property: JsonPropertyName("customer")] CreateCustomerContract Customer);

internal sealed record CreateCustomerContract(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("reference")] string Reference);

// Customer-Response.yaml / Customer.yaml
internal sealed record CustomerEnvelope(
    [property: JsonPropertyName("customer")] CustomerContract? Customer);

internal sealed record CustomerContract
{
    [JsonPropertyName("id")] public int? Id { get; init; }
}

// Create-Subscription-Request.yaml / Create-Subscription.yaml
internal sealed record CreateSubscriptionRequestContract(
    [property: JsonPropertyName("subscription")] CreateSubscriptionContract Subscription);

internal sealed record CreateSubscriptionContract(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    [property: JsonPropertyName("customer_id")] int CustomerId,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("payment_collection_method")] string PaymentCollectionMethod);

// Subscription-Response.yaml / Subscription.yaml
internal sealed record SubscriptionEnvelope(
    [property: JsonPropertyName("subscription")] SubscriptionContract? Subscription);

internal sealed record SubscriptionContract
{
    [JsonPropertyName("id")] public int? Id { get; init; }
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
    [JsonPropertyName("product_price_in_cents")] public long? ProductPriceInCents { get; init; }
    [JsonPropertyName("currency")] public string? Currency { get; init; }
    [JsonPropertyName("payment_collection_method")] public string? PaymentCollectionMethod { get; init; }
    [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; init; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; init; }
    [JsonPropertyName("cancel_at_end_of_period")] public bool? CancelAtEndOfPeriod { get; init; }
    [JsonPropertyName("product")] public ProductContract? Product { get; init; }
}
