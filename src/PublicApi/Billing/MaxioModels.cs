using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSiteResponse(MaxioSite Site);

internal sealed record MaxioProduct(
    string? Handle, string? Name, string? Description, long? PriceInCents, int? Interval,
    string? IntervalUnit, bool? RequireCreditCard, DateTimeOffset? ArchivedAt, MaxioProductFamily? ProductFamily);

internal sealed record MaxioProductFamily(string? Handle);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSite(string? Currency);

internal sealed record MaxioSubscription(
    long Id, string? Reference, MaxioCustomer? Customer, MaxioProduct? Product, long? ProductPriceInCents,
    string? Currency, string? State, DateTimeOffset? CurrentPeriodEndsAt);
