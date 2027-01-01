using System;
using System.Text.Json.Serialization;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioProductResponse([property: JsonRequired] MaxioProduct Product);
internal sealed record MaxioCustomerResponse([property: JsonRequired] MaxioCustomer Customer);
internal sealed record MaxioSubscriptionResponse([property: JsonRequired] MaxioSubscription Subscription);
internal sealed record MaxioSiteResponse([property: JsonRequired] MaxioSite Site);

internal sealed record MaxioProduct(
    string? Handle, string Name, [property: JsonRequired] long PriceInCents,
    int Interval, string IntervalUnit, bool RequireCreditCard, DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily);

internal sealed record MaxioProductFamily(string Handle, DateTimeOffset? ArchivedAt);
internal sealed record MaxioCustomer(long Id, string? Reference);
internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioSubscription(
    long Id, string? Reference, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, MaxioCustomer? Customer, MaxioProduct? Product);
