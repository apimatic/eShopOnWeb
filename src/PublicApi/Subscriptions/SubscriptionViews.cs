using System;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>A plan a logged-in shopper can subscribe to.</summary>
public sealed class SubscriptionPlanView
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
}

/// <summary>A subscription as Maxio currently reports it.</summary>
public sealed class SubscriptionView
{
    public long Id { get; set; }
    public string PlanHandle { get; set; } = string.Empty;
    public string PlanName { get; set; } = string.Empty;
    public long PriceInCents { get; set; }
    public decimal Price => PriceInCents / 100m;
    public string State { get; set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public string PaymentCollectionMethod { get; set; } = string.Empty;
    public DateTimeOffset? CreatedAt { get; set; }
}

public sealed record SubscriptionResult(SubscriptionView Subscription, bool Created);

public sealed record SubscriptionUser(string Id, string Email);
