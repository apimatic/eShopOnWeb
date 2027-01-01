using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioCustomerResponse([property: JsonRequired] MaxioCustomer Customer);
internal sealed record MaxioProductResponse([property: JsonRequired] MaxioProduct Product);
internal sealed record MaxioSiteResponse([property: JsonRequired] MaxioSite Site);
internal sealed record MaxioSubscriptionResponse([property: JsonRequired] MaxioSubscription Subscription);

internal sealed record MaxioCustomer([property: JsonRequired] long Id, string? Reference);
internal sealed record MaxioSite([property: JsonRequired] string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProduct(
    [property: JsonRequired] string Name,
    string? Handle,
    string? Description,
    [property: JsonRequired] long PriceInCents,
    [property: JsonRequired] int Interval,
    [property: JsonRequired] string IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool? RequireCreditCard);

internal sealed record MaxioSubscription(
    [property: JsonRequired] long Id,
    [property: JsonRequired] string State,
    MaxioProduct? Product,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    [property: JsonRequired] MaxioCustomer Customer);
