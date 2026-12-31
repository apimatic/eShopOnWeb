using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas, serialized using snake_case.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);

internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily? ProductFamily);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string? Reference);

internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, string Currency, long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt, Product? Product, Customer Customer);
