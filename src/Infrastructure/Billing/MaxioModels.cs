using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

// Only deserialize the fields needed for billing. In particular, never forward payment profiles or PII.
internal record SiteResponse(Site Site);
internal record Site(string Currency);
internal record ProductResponse(Product Product);
internal record ProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal record Product(string Handle, string Name, long? PriceInCents, int Interval, string IntervalUnit,
    ProductFamily ProductFamily, DateTimeOffset? ArchivedAt, bool RequireCreditCard,
    bool RequireShippingAddress, bool RequireBillingAddress);
internal record CustomerResponse(Customer Customer);
internal record Customer(long Id, string Reference);
internal record SubscriptionResponse(MaxioSubscription Subscription);
internal record MaxioSubscription(long Id, string Reference, string State, Customer Customer, Product Product,
    string Currency, long? ProductPriceInCents, DateTimeOffset? NextAssessmentAt, DateTimeOffset? CurrentPeriodEndsAt);
