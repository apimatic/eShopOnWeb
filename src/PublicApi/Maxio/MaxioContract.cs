using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

// Wire models for the subset used from maxio-spec/maxio/components/schemas.
internal sealed record SiteResponse(MaxioSite Site);
internal sealed record MaxioSite(long Id, string Currency);
internal sealed record ProductFamilyResponse(MaxioProductFamily ProductFamily);
internal sealed record MaxioProductFamily(long Id, string Handle, DateTimeOffset? ArchivedAt);
internal sealed record ProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description, long PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard,
    bool? RequireShippingAddress, MaxioProductFamily ProductFamily);
internal sealed record CustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record CreateCustomerRequest(CreateCustomer Customer);
internal sealed record CreateCustomer(string FirstName, string LastName, string Email, string Reference);
internal sealed record SubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string? Reference, string State, long ProductPriceInCents,
    DateTimeOffset? CurrentPeriodEndsAt, string Currency, MaxioCustomer Customer, MaxioProduct? Product);
internal sealed record CreateSubscriptionRequest(CreateSubscription Subscription);
internal sealed record CreateSubscription(string ProductHandle, long CustomerId, string Reference, string PaymentCollectionMethod);
