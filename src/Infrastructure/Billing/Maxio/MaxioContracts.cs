using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of maxio-spec/maxio/openapi.yaml this application uses. Property names are the wire names.

/// <summary>components/schemas/Product-Response.yaml</summary>
internal sealed record ProductResponse(
    [property: JsonPropertyName("product")] ProductContract? Product);

/// <summary>components/schemas/Product.yaml</summary>
internal sealed record ProductContract(
    [property: JsonPropertyName("handle")] string? Handle,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("price_in_cents")] long PriceInCents,
    [property: JsonPropertyName("interval")] int Interval,
    [property: JsonPropertyName("interval_unit")] string? IntervalUnit,
    [property: JsonPropertyName("require_credit_card")] bool RequireCreditCard,
    [property: JsonPropertyName("initial_charge_in_cents")] long? InitialChargeInCents,
    [property: JsonPropertyName("trial_interval")] int? TrialInterval,
    [property: JsonPropertyName("trial_interval_unit")] string? TrialIntervalUnit,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt,
    [property: JsonPropertyName("product_family")] ProductFamilyContract? ProductFamily);

/// <summary>components/schemas/Product-Family.yaml</summary>
internal sealed record ProductFamilyContract(
    [property: JsonPropertyName("handle")] string? Handle);

/// <summary>components/schemas/Customer-Response.yaml</summary>
internal sealed record CustomerResponse(
    [property: JsonPropertyName("customer")] CustomerContract? Customer);

/// <summary>components/schemas/Customer.yaml</summary>
internal sealed record CustomerContract(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("reference")] string? Reference);

/// <summary>components/schemas/Create-Customer-Request.yaml</summary>
internal sealed record CreateCustomerRequest(
    [property: JsonPropertyName("customer")] CreateCustomerContract Customer);

/// <summary>components/schemas/Create-Customer.yaml</summary>
internal sealed record CreateCustomerContract(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("reference")] string Reference);

/// <summary>components/schemas/Subscription-Response.yaml</summary>
internal sealed record SubscriptionResponse(
    [property: JsonPropertyName("subscription")] SubscriptionContract? Subscription);

/// <summary>components/schemas/Subscription.yaml</summary>
internal sealed record SubscriptionContract(
    [property: JsonPropertyName("id")] long Id,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("reference")] string? Reference,
    [property: JsonPropertyName("product_price_in_cents")] long ProductPriceInCents,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("current_period_ends_at")] DateTimeOffset? CurrentPeriodEndsAt,
    [property: JsonPropertyName("next_assessment_at")] DateTimeOffset? NextAssessmentAt,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("cancel_at_end_of_period")] bool? CancelAtEndOfPeriod,
    [property: JsonPropertyName("payment_collection_method")] string? PaymentCollectionMethod,
    [property: JsonPropertyName("product")] ProductContract? Product);

/// <summary>components/schemas/Create-Subscription-Request.yaml</summary>
internal sealed record CreateSubscriptionRequest(
    [property: JsonPropertyName("subscription")] CreateSubscriptionContract Subscription);

/// <summary>components/schemas/Create-Subscription.yaml</summary>
internal sealed record CreateSubscriptionContract(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    [property: JsonPropertyName("customer_id")] long CustomerId,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("payment_collection_method")] string PaymentCollectionMethod);
