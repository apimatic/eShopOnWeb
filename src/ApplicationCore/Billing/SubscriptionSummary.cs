using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

public sealed record SubscriptionSummary(
    long Id,
    long CustomerId,
    string PlanHandle,
    string PlanName,
    int PriceInCents,
    decimal Price,
    int Interval,
    string IntervalUnit,
    string State,
    DateTimeOffset? NextBillingDate,
    DateTimeOffset? CurrentPeriodEndsAt,
    DateTimeOffset? CreatedAt,
    string? PaymentCollectionMethod);
