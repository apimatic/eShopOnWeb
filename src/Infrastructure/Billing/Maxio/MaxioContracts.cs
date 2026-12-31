using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the Maxio Advanced Billing JSON contract that this integration reads and writes.
// Reference: https://developers.maxio.com (serialized with snake_case naming).

internal record SiteEnvelope(SiteDto? Site);

internal record SiteDto(string? Currency, bool RelationshipInvoicingEnabled);

internal record ProductEnvelope(ProductDto? Product);

internal record ProductDto(
    string? Name,
    string? Handle,
    string? Description,
    long PriceInCents,
    int Interval,
    string? IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerEnvelope(CustomerDto? Customer);

internal record CustomerDto(long Id, string? Reference);

internal record CreateCustomerEnvelope(CreateCustomerDto Customer);

internal record CreateCustomerDto(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionEnvelope(SubscriptionDto? Subscription);

internal record SubscriptionDto(
    long Id,
    string? State,
    long ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    ProductDto? Product);

internal record CreateSubscriptionEnvelope(CreateSubscriptionDto Subscription);

internal record CreateSubscriptionDto(
    [property: JsonPropertyName("product_handle")] string ProductHandle,
    long CustomerId,
    string Reference,
    string PaymentCollectionMethod);
