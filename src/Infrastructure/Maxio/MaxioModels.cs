using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// The subset of maxio-spec/maxio/components/schemas used by this integration.
// The API wraps individual resources, including each element in list responses.
internal record SiteResponse(Site? Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product? Product);
internal record ProductFamily(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int Interval,
    string? IntervalUnit, ProductFamily? ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record CreateCustomer(string Reference, string Email, string FirstName, string LastName);

internal record SubscriptionResponse(Subscription? Subscription);
internal record Subscription(long Id, string? Reference, Customer? Customer, Product? Product,
    long? ProductPriceInCents, string? Currency, string? State, DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt);
internal record CreateSubscription(long CustomerId, string ProductHandle, string Reference,
    string PaymentCollectionMethod);
