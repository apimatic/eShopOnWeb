using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire types for the subset of the Maxio Advanced Billing OpenAPI specification (maxio-spec/) used here.
// Only the fields this application reads or writes are declared.

internal record ProductResponse([property: JsonPropertyName("product")] MaxioProduct Product);

internal record MaxioProduct
{
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("handle")] public string? Handle { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("price_in_cents")] public long PriceInCents { get; init; }
    [JsonPropertyName("interval")] public int Interval { get; init; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; init; }
    [JsonPropertyName("require_credit_card")] public bool RequireCreditCard { get; init; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; init; }
}

internal record CustomerResponse([property: JsonPropertyName("customer")] MaxioCustomer Customer);

internal record MaxioCustomer
{
    [JsonPropertyName("id")] public int Id { get; init; }
}

internal record CreateCustomerRequest([property: JsonPropertyName("customer")] CreateCustomer Customer);

internal record CreateCustomer
{
    [JsonPropertyName("first_name")] public required string FirstName { get; init; }
    [JsonPropertyName("last_name")] public required string LastName { get; init; }
    [JsonPropertyName("email")] public required string Email { get; init; }
    [JsonPropertyName("reference")] public required string Reference { get; init; }
}

internal record SubscriptionResponse([property: JsonPropertyName("subscription")] MaxioSubscription Subscription);

internal record MaxioSubscription
{
    [JsonPropertyName("id")] public int Id { get; init; }
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("product_price_in_cents")] public long? ProductPriceInCents { get; init; }
    [JsonPropertyName("currency")] public string? Currency { get; init; }
    [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; init; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
    [JsonPropertyName("product")] public MaxioProduct? Product { get; init; }
}

internal record CreateSubscriptionRequest([property: JsonPropertyName("subscription")] CreateSubscription Subscription);

internal record CreateSubscription
{
    [JsonPropertyName("product_handle")] public required string ProductHandle { get; init; }
    [JsonPropertyName("customer_id")] public required int CustomerId { get; init; }
    [JsonPropertyName("reference")] public required string Reference { get; init; }

    [JsonPropertyName("payment_collection_method")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaymentCollectionMethod { get; init; }
}

internal record SiteResponse([property: JsonPropertyName("site")] MaxioSite Site);

internal record MaxioSite
{
    [JsonPropertyName("relationship_invoicing_enabled")] public bool RelationshipInvoicingEnabled { get; init; }
}
