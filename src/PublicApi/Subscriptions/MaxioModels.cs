using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed record MaxioProductResponse(MaxioProduct Product);
internal sealed record MaxioCustomerResponse(MaxioCustomer Customer);
internal sealed record MaxioSubscriptionResponse(MaxioSubscription Subscription);

internal sealed record MaxioProduct(
    string? Handle,
    string? Name,
    string? Description,
    long? PriceInCents,
    int? Interval,
    string? IntervalUnit,
    DateTimeOffset? ArchivedAt,
    bool? RequireCreditCard);

internal sealed record MaxioCustomer(long Id, string? Reference);

internal sealed record MaxioSubscription(
    long Id,
    string? Reference,
    MaxioCustomer? Customer,
    MaxioProduct? Product,
    long? ProductPriceInCents,
    string? Currency,
    string? State,
    DateTimeOffset? NextAssessmentAt,
    DateTimeOffset? CurrentPeriodEndsAt);
