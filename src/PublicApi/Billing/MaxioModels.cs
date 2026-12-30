using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioSiteResponse([property: JsonRequired] MaxioSite Site);

internal sealed record MaxioSite([property: JsonRequired] string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse([property: JsonRequired] MaxioProduct Product);

internal sealed record MaxioProduct(
    string? Handle,
    [property: JsonRequired] string Name,
    string? Description,
    [property: JsonRequired] long PriceInCents,
    [property: JsonRequired] int Interval,
    [property: JsonRequired] string IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

internal sealed record MaxioProductFamily(string Handle, DateTimeOffset? ArchivedAt);

internal sealed record MaxioCustomerResponse([property: JsonRequired] MaxioCustomer Customer);

internal sealed record MaxioCustomer([property: JsonRequired] long Id, string? Reference);

internal sealed record MaxioSubscriptionResponse([property: JsonRequired] MaxioSubscription Subscription);

internal sealed record MaxioSubscription(
    [property: JsonRequired] long Id,
    string? Reference,
    MaxioCustomer? Customer,
    MaxioProduct? Product,
    long? ProductPriceInCents,
    string? Currency,
    [property: JsonRequired] string State,
    DateTimeOffset? NextAssessmentAt);
