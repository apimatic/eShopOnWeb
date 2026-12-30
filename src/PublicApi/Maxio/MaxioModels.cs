using System;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSiteResponse(MaxioSite Site);

internal sealed record MaxioProduct(
    string Handle, string Name, string? Description, long? PriceInCents, int Interval,
    string IntervalUnit, bool? RequireCreditCard, DateTimeOffset? ArchivedAt);

internal sealed record MaxioSite(string Currency, bool RelationshipInvoicingEnabled);

internal sealed record MaxioCustomer(long Id, string Reference);

internal sealed record MaxioSubscription(
    long Id, string Reference, string State, long? ProductPriceInCents, string Currency,
    DateTimeOffset? NextAssessmentAt, MaxioProduct? Product, MaxioCustomer Customer);
