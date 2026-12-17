using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscription;

public sealed record SubscriptionInfo(
    int? Id,
    string? Reference,
    int? CustomerId,
    string? PlanHandle,
    string? PlanName,
    long? PriceInCents,
    decimal? Price,
    string? State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? ActivatedAt,
    DateTimeOffset? CreatedAt,
    DateTimeOffset? ExpiresAt,
    string? PaymentCollectionMethod);
