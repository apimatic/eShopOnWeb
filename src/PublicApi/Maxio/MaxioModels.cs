using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed record ProductEnvelope([property: JsonRequired] MaxioProduct Product);
internal sealed record CustomerEnvelope([property: JsonRequired] MaxioCustomer Customer);
internal sealed record SubscriptionEnvelope([property: JsonRequired] MaxioSubscription Subscription);
internal sealed record SiteEnvelope([property: JsonRequired] MaxioSite Site);

internal sealed record MaxioSite(string Currency);
internal sealed record MaxioFamily(string Handle);
internal sealed record MaxioProduct(string? Handle, string Name, string? Description, [property: JsonRequired] long PriceInCents,
    int Interval, string IntervalUnit, DateTimeOffset? ArchivedAt, bool RequireCreditCard, MaxioFamily? ProductFamily);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscription(long Id, string? Reference, MaxioCustomer Customer, MaxioProduct? Product,
    [property: JsonRequired] long ProductPriceInCents, string Currency, string State, DateTimeOffset? CurrentPeriodEndsAt);
