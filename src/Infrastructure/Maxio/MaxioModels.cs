using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

internal sealed record MaxioProductResponse(MaxioProduct Product);

internal sealed record MaxioProduct(
    string? Handle, string Name, string? Description, long PriceInCents, int Interval, string IntervalUnit,
    DateTimeOffset? ArchivedAt, bool RequireCreditCard, bool RequireBillingAddress, bool RequireShippingAddress)
{
    public bool CanSubscribe => ArchivedAt is null && !string.IsNullOrWhiteSpace(Handle)
        && !RequireCreditCard && !RequireBillingAddress && !RequireShippingAddress;
}

internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string Reference);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(long Id, string State, long ProductPriceInCents, string? Currency,
    DateTimeOffset? NextAssessmentAt, MaxioProduct? Product, MaxioCustomer Customer);

public sealed record SubscriptionPlan(string Handle, string Name, string? Description, long PriceInCents,
    string Currency, int Interval, string IntervalUnit);

public sealed record ShopperSubscription(long Id, string? PlanHandle, string PlanName, long PriceInCents,
    string Currency, int Interval, string IntervalUnit, string State, DateTimeOffset? NextBillingAt);

public sealed record SubscriptionEnrollment(ShopperSubscription Subscription, bool Created);
