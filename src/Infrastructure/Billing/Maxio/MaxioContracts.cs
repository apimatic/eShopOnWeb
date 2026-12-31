using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Subsets of the schemas in the Maxio OpenAPI specification (maxio-spec/maxio/components/schemas),
// limited to the fields this application sends or reads.

/// <summary>Product-Response.yaml</summary>
internal sealed record ProductResponse([property: JsonPropertyName("product")] Product? Product);

/// <summary>Product.yaml</summary>
internal sealed record Product(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("handle")] string? Handle,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("price_in_cents")] long PriceInCents,
    [property: JsonPropertyName("interval")] int Interval,
    [property: JsonPropertyName("interval_unit")] string? IntervalUnit,
    [property: JsonPropertyName("require_credit_card")] bool RequireCreditCard,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt);

/// <summary>Customer-Response.yaml</summary>
internal sealed record CustomerResponse([property: JsonPropertyName("customer")] Customer? Customer);

/// <summary>Customer.yaml</summary>
internal sealed record Customer(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("reference")] string? Reference);

/// <summary>Create-Customer-Request.yaml</summary>
internal sealed record CreateCustomerRequest([property: JsonPropertyName("customer")] CreateCustomer Customer);

/// <summary>Create-Customer.yaml</summary>
internal sealed record CreateCustomer(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("reference")] string Reference);

/// <summary>Subscription-Response.yaml</summary>
internal sealed record SubscriptionResponse([property: JsonPropertyName("subscription")] Subscription? Subscription);

/// <summary>Subscription.yaml</summary>
internal sealed record Subscription(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("reference")] string? Reference,
    [property: JsonPropertyName("product_price_in_cents")] long ProductPriceInCents,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("next_assessment_at")] DateTimeOffset? NextAssessmentAt,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("cancel_at_end_of_period")] bool? CancelAtEndOfPeriod,
    [property: JsonPropertyName("payment_collection_method")] string? PaymentCollectionMethod,
    [property: JsonPropertyName("customer")] Customer? Customer,
    [property: JsonPropertyName("product")] Product? Product);

/// <summary>Create-Subscription-Request.yaml</summary>
internal sealed record CreateSubscriptionRequest(
    [property: JsonPropertyName("subscription")] CreateSubscription Subscription);

/// <summary>Create-Subscription.yaml</summary>
internal sealed record CreateSubscription(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    [property: JsonPropertyName("customer_id")] int CustomerId,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("payment_collection_method")] string PaymentCollectionMethod);
