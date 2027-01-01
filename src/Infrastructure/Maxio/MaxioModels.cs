using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Only deserialize billing fields needed by the shopper API.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);

internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard,
    bool RequireBillingAddress, bool RequireShippingAddress);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);

internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, Customer Customer, Product? Product, long? ProductPriceInCents,
    string Currency, string State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
