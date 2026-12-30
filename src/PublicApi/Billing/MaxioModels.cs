using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioSiteResponse(MaxioSite? Site);
internal sealed record MaxioSite(string? Currency, bool? RelationshipInvoicingEnabled, bool? Test);

internal sealed record MaxioProductResponse(MaxioProduct? Product);
internal sealed record MaxioProductFamily(string? Handle);
internal sealed record MaxioProduct(string? Handle, string? Name, string? Description, long? PriceInCents,
    int? Interval, string? IntervalUnit, bool? RequireCreditCard, DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily)
{
    internal bool IsAvailable => ArchivedAt is null && RequireCreditCard == false;
}

internal sealed record MaxioCustomerResponse(MaxioCustomer? Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription? Subscription);
internal sealed record MaxioSubscription(long Id, string? State, long? ProductPriceInCents, string? Currency,
    DateTimeOffset? CurrentPeriodEndsAt, bool? CancelAtEndOfPeriod, MaxioProduct? Product, MaxioCustomer? Customer);
