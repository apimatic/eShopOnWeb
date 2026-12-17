using System;

namespace Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

public sealed class SubscriptionInfo
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string? CustomerReference { get; init; }
    public long? PlanId { get; init; }
    public string? PlanHandle { get; init; }
    public string? PlanName { get; init; }
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public int? Interval { get; init; }
    public string? IntervalUnit { get; init; }
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodStartsAt { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string? Reference { get; init; }
    public string? Currency { get; init; }
    public long? BalanceInCents { get; init; }
    public string? PaymentCollectionMethod { get; init; }
}

public sealed class SubscriptionEnrollmentResult
{
    public SubscriptionEnrollmentResult(SubscriptionInfo subscription, bool created)
    {
        Subscription = subscription;
        Created = created;
    }

    public SubscriptionInfo Subscription { get; }
    public bool Created { get; }
}
