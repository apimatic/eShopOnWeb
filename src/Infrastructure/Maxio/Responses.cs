using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

// Keep Maxio envelopes and customer details off the public API.
internal record SiteResponse(Site? Site);
internal record Site(string? Currency, bool? RelationshipInvoicingEnabled);
internal record CustomerResponse(Customer? Customer);
internal record Customer(long Id, string? Reference);
internal record ProductResponse(Product? Product);
internal record Family(string? Handle, DateTimeOffset? ArchivedAt);
internal record Product(string? Handle, string? Name, long? PriceInCents, int? Interval,
    string? IntervalUnit, Family? ProductFamily, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);
internal record SubscriptionResponse(BilledSubscription? Subscription);
internal record BilledSubscription(long Id, Customer? Customer, Product? Product, string? State,
    string? Currency, long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt);
