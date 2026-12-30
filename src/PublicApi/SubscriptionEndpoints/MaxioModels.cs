using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record MaxioSiteResponse(MaxioSite Site);
internal sealed record MaxioSite(string Currency, bool? RelationshipInvoicingEnabled);

internal sealed record MaxioProductFamilyResponse(MaxioProductFamily ProductFamily);
internal sealed record MaxioProductFamily(long Id, string Handle, DateTimeOffset? ArchivedAt);

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioProduct(
    string Handle,
    string Name,
    long? PriceInCents,
    int? Interval,
    string IntervalUnit,
    bool? RequireCreditCard,
    DateTimeOffset? ArchivedAt,
    MaxioProductFamily? ProductFamily)
{
    internal bool CanSubscribe => ArchivedAt is null && RequireCreditCard == false;
}

internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioCustomer(long Id, string Reference);
internal sealed record MaxioCreateCustomer(string Reference, string FirstName, string LastName, string Email);

internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);
internal sealed record MaxioSubscription(
    long Id,
    string Reference,
    MaxioCustomer? Customer,
    MaxioProduct? Product,
    long? ProductPriceInCents,
    string? Currency,
    string State,
    DateTimeOffset? CurrentPeriodEndsAt,
    bool? CancelAtEndOfPeriod,
    string? PaymentCollectionMethod);
internal sealed record MaxioCreateSubscription(
    string Reference,
    long CustomerId,
    string ProductHandle,
    string PaymentCollectionMethod);
