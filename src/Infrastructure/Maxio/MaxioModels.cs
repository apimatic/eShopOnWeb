using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Projections of maxio-spec/maxio/components/schemas. Keep billing and customer
// details out of the public responses, including on validation failures.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record Product(string? Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, ProductFamily ProductFamily);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, string Currency, DateTimeOffset? NextAssessmentAt,
    long? ProductPriceInCents, Customer Customer, Product? Product);
