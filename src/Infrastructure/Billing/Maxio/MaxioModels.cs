using System;
using System.Text.Json.Serialization;

// Wire shapes from maxio-spec, limited to the fields this application uses.
namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

public sealed record MaxioProductResponse(
    [property: JsonPropertyName("product")] MaxioProduct Product);

public sealed record MaxioProduct
{
    [JsonPropertyName("handle")] public string? Handle { get; init; }
    [JsonPropertyName("name")] public string? Name { get; init; }
    [JsonPropertyName("description")] public string? Description { get; init; }
    [JsonPropertyName("price_in_cents")] public long? PriceInCents { get; init; }
    [JsonPropertyName("interval")] public int? Interval { get; init; }
    [JsonPropertyName("interval_unit")] public string? IntervalUnit { get; init; }
    [JsonPropertyName("require_credit_card")] public bool? RequireCreditCard { get; init; }
    [JsonPropertyName("archived_at")] public DateTimeOffset? ArchivedAt { get; init; }
}

public sealed record MaxioCustomerResponse(
    [property: JsonPropertyName("customer")] MaxioCustomer Customer);

public sealed record MaxioCustomer
{
    [JsonPropertyName("id")] public int Id { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
}

public sealed record MaxioCreateCustomerRequest(
    [property: JsonPropertyName("customer")] MaxioCreateCustomer Customer);

public sealed record MaxioCreateCustomer(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("reference")] string Reference);

public sealed record MaxioSubscriptionResponse(
    [property: JsonPropertyName("subscription")] MaxioSubscription Subscription);

public sealed record MaxioSubscription
{
    [JsonPropertyName("id")] public int Id { get; init; }
    [JsonPropertyName("state")] public string? State { get; init; }
    [JsonPropertyName("reference")] public string? Reference { get; init; }
    [JsonPropertyName("product_price_in_cents")] public long? ProductPriceInCents { get; init; }
    [JsonPropertyName("currency")] public string? Currency { get; init; }
    [JsonPropertyName("created_at")] public DateTimeOffset? CreatedAt { get; init; }
    [JsonPropertyName("current_period_ends_at")] public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    [JsonPropertyName("next_assessment_at")] public DateTimeOffset? NextAssessmentAt { get; init; }
    [JsonPropertyName("cancel_at_end_of_period")] public bool? CancelAtEndOfPeriod { get; init; }

    /// <summary>Null for subscriptions that are not built on a product.</summary>
    [JsonPropertyName("product")] public MaxioProduct? Product { get; init; }
}

public sealed record MaxioCreateSubscriptionRequest(
    [property: JsonPropertyName("subscription")] MaxioCreateSubscription Subscription);

public sealed record MaxioCreateSubscription(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    [property: JsonPropertyName("customer_id")] int CustomerId,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("payment_collection_method")] string PaymentCollectionMethod);
