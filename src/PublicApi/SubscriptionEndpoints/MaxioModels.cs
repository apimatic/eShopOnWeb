using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record MaxioSiteEnvelope(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool Test, bool? RelationshipInvoicingEnabled);
internal sealed record MaxioProductEnvelope(MaxioProduct Product);
internal sealed record MaxioProduct(long Id, string? Handle, string Name, long PriceInCents, int Interval,
    string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard)
{
    public SubscriptionPlan ToPlan(string currency, long? subscribedPrice = null) =>
        new(Handle ?? "", Name, subscribedPrice ?? PriceInCents, currency, Interval, IntervalUnit);
}

internal sealed record MaxioCustomerEnvelope(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscriptionEnvelope(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string? Reference, MaxioCustomer Customer, MaxioProduct? Product,
    long? ProductPriceInCents, string Currency, string State, DateTimeOffset? NextAssessmentAt);
