using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

// The subset of the schemas in maxio-spec/ that this integration reads or writes.
// Property names map to the spec's snake_case names through the client's naming policy.

internal record SiteResponse(Site? Site);

internal record Site(string? Currency, bool? RelationshipInvoicingEnabled);

internal record ProductResponse(Product? Product);

internal record Product(
    long Id,
    string? Name,
    string? Handle,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal record CustomerResponse(Customer? Customer);

internal record Customer(long Id, string? Reference);

internal record CreateCustomerRequest(CreateCustomer Customer);

internal record CreateCustomer(string FirstName, string LastName, string Email, string Reference);

internal record SubscriptionResponse(Subscription? Subscription);

internal record Subscription(
    long Id,
    string? State,
    string? Reference,
    long? ProductPriceInCents,
    string? Currency,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod,
    Customer? Customer,
    Product? Product);

internal record CreateSubscriptionRequest(CreateSubscription Subscription);

internal record CreateSubscription(
    string ProductHandle,
    long CustomerId,
    string Reference,
    string? PaymentCollectionMethod);
