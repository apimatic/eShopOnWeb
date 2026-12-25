using System;

namespace Microsoft.eShopWeb.PublicApi.Billing.Maxio;

internal sealed record SiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool Test);
internal sealed record ProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(long Id, string? Handle, string Name, long? PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool? RequireCreditCard);
internal sealed record CustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record SubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string? Reference, MaxioCustomer Customer, MaxioProduct? Product,
    long? ProductPriceInCents, string Currency, string State, DateTimeOffset? NextAssessmentAt);
