using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// Wire shapes of the parts of the Maxio Advanced Billing API that we use.
// Reference: https://developers.maxio.com (only the fields read or written here are declared).

internal sealed record SiteEnvelope([property: JsonPropertyName("site")] MaxioSite? Site);

internal sealed record MaxioSite(
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("relationship_invoicing_enabled")] bool RelationshipInvoicingEnabled);

internal sealed record ProductEnvelope([property: JsonPropertyName("product")] MaxioProduct? Product);

internal sealed record MaxioProduct(
    [property: JsonPropertyName("handle")] string? Handle,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("price_in_cents")] long? PriceInCents,
    [property: JsonPropertyName("interval")] int? Interval,
    [property: JsonPropertyName("interval_unit")] string? IntervalUnit,
    [property: JsonPropertyName("require_credit_card")] bool? RequireCreditCard,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt);

internal sealed record CustomerEnvelope([property: JsonPropertyName("customer")] MaxioCustomer? Customer);

internal sealed record MaxioCustomer([property: JsonPropertyName("id")] long Id);

internal sealed record SubscriptionEnvelope(
    [property: JsonPropertyName("subscription")] MaxioSubscription? Subscription);

internal sealed record MaxioSubscription(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("reference")] string? Reference,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("product_price_in_cents")] long? ProductPriceInCents,
    [property: JsonPropertyName("next_assessment_at")] DateTimeOffset? NextAssessmentAt,
    [property: JsonPropertyName("current_period_ends_at")] DateTimeOffset? CurrentPeriodEndsAt,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("cancel_at_end_of_period")] bool? CancelAtEndOfPeriod,
    [property: JsonPropertyName("customer")] MaxioCustomer? Customer,
    [property: JsonPropertyName("product")] MaxioProduct? Product);

internal sealed record CreateCustomerEnvelope([property: JsonPropertyName("customer")] CreateCustomerBody Customer);

internal sealed record CreateCustomerBody(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("reference")] string Reference);

internal sealed record CreateSubscriptionEnvelope(
    [property: JsonPropertyName("subscription")] CreateSubscriptionBody Subscription);

internal sealed record CreateSubscriptionBody(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    [property: JsonPropertyName("customer_id")] long CustomerId,
    [property: JsonPropertyName("payment_collection_method")] string PaymentCollectionMethod,
    [property: JsonPropertyName("reference")] string Reference);
