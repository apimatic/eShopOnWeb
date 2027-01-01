using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record MaxioSiteEnvelope([property: JsonRequired] MaxioSite Site);
internal sealed record MaxioProductEnvelope([property: JsonRequired] MaxioProduct Product);
internal sealed record MaxioCustomerEnvelope([property: JsonRequired] MaxioCustomer Customer);
internal sealed record MaxioSubscriptionEnvelope([property: JsonRequired] MaxioSubscription Subscription);

internal sealed record MaxioSite([property: JsonRequired] string Currency, bool RelationshipInvoicingEnabled);
internal sealed record MaxioProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal sealed record MaxioProduct(
    string? Handle,
    string Name,
    string? Description,
    [property: JsonRequired] long PriceInCents,
    int Interval,
    string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool RequireCreditCard,
    MaxioProductFamily? ProductFamily);

internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSubscription(
    long Id,
    string? Reference,
    string State,
    string Currency,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    MaxioProduct? Product,
    MaxioCustomer Customer);
