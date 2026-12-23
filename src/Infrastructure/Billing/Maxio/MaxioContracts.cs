using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the schemas in maxio-spec/ that this integration reads or writes.

internal sealed record ProductResponse(
    [property: JsonPropertyName("product")] Product? Product);

internal sealed record Product(
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("handle")] string? Handle,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("price_in_cents")] long? PriceInCents,
    [property: JsonPropertyName("interval")] int? Interval,
    [property: JsonPropertyName("interval_unit")] string? IntervalUnit,
    [property: JsonPropertyName("initial_charge_in_cents")] long? InitialChargeInCents,
    [property: JsonPropertyName("trial_price_in_cents")] long? TrialPriceInCents,
    [property: JsonPropertyName("trial_interval")] int? TrialInterval,
    [property: JsonPropertyName("trial_interval_unit")] string? TrialIntervalUnit,
    [property: JsonPropertyName("require_credit_card")] bool? RequireCreditCard,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt);

internal sealed record CustomerResponse(
    [property: JsonPropertyName("customer")] Customer? Customer);

internal sealed record Customer(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("reference")] string? Reference);

internal sealed record CreateCustomerRequest(
    [property: JsonPropertyName("customer")] CreateCustomer Customer);

internal sealed record CreateCustomer(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("reference")] string Reference);

internal sealed record SubscriptionResponse(
    [property: JsonPropertyName("subscription")] Subscription? Subscription);

internal sealed record Subscription(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("reference")] string? Reference,
    [property: JsonPropertyName("product_price_in_cents")] long? ProductPriceInCents,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("next_assessment_at")] DateTimeOffset? NextAssessmentAt,
    [property: JsonPropertyName("current_period_ends_at")] DateTimeOffset? CurrentPeriodEndsAt,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("cancel_at_end_of_period")] bool? CancelAtEndOfPeriod,
    [property: JsonPropertyName("product")] Product? Product);

internal sealed record CreateSubscriptionRequest(
    [property: JsonPropertyName("subscription")] CreateSubscription Subscription);

internal sealed record CreateSubscription(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    [property: JsonPropertyName("customer_id")] long CustomerId,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("payment_collection_method")] string PaymentCollectionMethod);

internal sealed record SiteResponse(
    [property: JsonPropertyName("site")] Site? Site);

internal sealed record Site(
    [property: JsonPropertyName("relationship_invoicing_enabled")] bool? RelationshipInvoicingEnabled);
