using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Subset of maxio-spec/maxio/components/schemas, using snake_case on the wire.
// Nullable numeric fields distinguish missing data from an actual zero price.
internal record SiteResponse(Site Site);
internal record Site(string Currency, bool? RelationshipInvoicingEnabled);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string Name, long? PriceInCents, int? Interval,
    string IntervalUnit, ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard);

internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);

internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string State, Customer Customer, [property: JsonRequired] Product? Product,
    long? ProductPriceInCents, string Currency, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
