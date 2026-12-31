using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Advanced Billing OpenAPI schemas this integration uses.
// Each type is named after its schema in maxio-spec/maxio/components/schemas.

public record MaxioSiteResponse(
    [property: JsonPropertyName("site")] MaxioSite? Site);

public record MaxioSite(
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("relationship_invoicing_enabled")] bool RelationshipInvoicingEnabled);

public record MaxioProductResponse(
    [property: JsonPropertyName("product")] MaxioProduct? Product);

public record MaxioProduct(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("name")] string? Name,
    [property: JsonPropertyName("handle")] string? Handle,
    [property: JsonPropertyName("description")] string? Description,
    [property: JsonPropertyName("price_in_cents")] long PriceInCents,
    [property: JsonPropertyName("interval")] int Interval,
    [property: JsonPropertyName("interval_unit")] string? IntervalUnit,
    [property: JsonPropertyName("require_credit_card")] bool RequireCreditCard,
    [property: JsonPropertyName("archived_at")] DateTimeOffset? ArchivedAt);

public record MaxioCustomerResponse(
    [property: JsonPropertyName("customer")] MaxioCustomer? Customer);

public record MaxioCustomer(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("reference")] string? Reference);

public record MaxioCreateCustomerRequest(
    [property: JsonPropertyName("customer")] MaxioCreateCustomer Customer);

public record MaxioCreateCustomer(
    [property: JsonPropertyName("first_name")] string FirstName,
    [property: JsonPropertyName("last_name")] string LastName,
    [property: JsonPropertyName("email")] string Email,
    [property: JsonPropertyName("reference")] string Reference);

public record MaxioSubscriptionResponse(
    [property: JsonPropertyName("subscription")] MaxioSubscription? Subscription);

public record MaxioSubscription(
    [property: JsonPropertyName("id")] int Id,
    [property: JsonPropertyName("state")] string? State,
    [property: JsonPropertyName("product_price_in_cents")] long ProductPriceInCents,
    [property: JsonPropertyName("currency")] string? Currency,
    [property: JsonPropertyName("next_assessment_at")] DateTimeOffset? NextAssessmentAt,
    [property: JsonPropertyName("current_period_ends_at")] DateTimeOffset? CurrentPeriodEndsAt,
    [property: JsonPropertyName("created_at")] DateTimeOffset? CreatedAt,
    [property: JsonPropertyName("cancel_at_end_of_period")] bool? CancelAtEndOfPeriod,
    [property: JsonPropertyName("payment_collection_method")] string? PaymentCollectionMethod,
    [property: JsonPropertyName("customer")] MaxioCustomer? Customer,
    [property: JsonPropertyName("product")] MaxioProduct? Product);

public record MaxioCreateSubscriptionRequest(
    [property: JsonPropertyName("subscription")] MaxioCreateSubscription Subscription);

public record MaxioCreateSubscription(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    [property: JsonPropertyName("customer_id")] int CustomerId,
    [property: JsonPropertyName("reference")] string Reference,
    [property: JsonPropertyName("payment_collection_method")] string PaymentCollectionMethod);
