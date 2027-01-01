using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(long Id, string Currency, bool Test, bool RelationshipInvoicingEnabled);

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(
    string? Handle,
    string Name,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    bool RequireCreditCard,
    DateTimeOffset? ArchivedAt);

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id,
    string State,
    string? Reference,
    string Currency,
    long? ProductPriceInCents,
    DateTimeOffset? NextAssessmentAt,
    MaxioCustomer Customer,
    MaxioProduct? Product);
