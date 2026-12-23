using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas. Never expose raw customer or payment data.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool? RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily ProductFamily);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(Subscription Subscription);
internal record Subscription(long Id, Customer Customer, Product? Product, long? ProductPriceInCents,
    string Currency, string State, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
