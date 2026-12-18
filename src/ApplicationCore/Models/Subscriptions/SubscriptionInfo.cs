using System;
using System.Collections.Generic;

namespace Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

public sealed record SubscriptionInfo
{
    public long Id { get; init; }
    public long CustomerId { get; init; }
    public string CustomerReference { get; init; } = string.Empty;
    public long? ProductId { get; init; }
    public long? ProductPricePointId { get; init; }
    public string PlanHandle { get; init; } = string.Empty;
    public string PlanName { get; init; } = string.Empty;
    public long PriceInCents { get; init; }
    public decimal Price => PriceInCents / 100m;
    public string? Currency { get; init; }
    public int Interval { get; init; }
    public string IntervalUnit { get; init; } = string.Empty;
    public string State { get; init; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; init; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public DateTimeOffset? ActivatedAt { get; init; }
    public DateTimeOffset? TrialEndedAt { get; init; }
    public DateTimeOffset? ExpiresAt { get; init; }
    public DateTimeOffset? CanceledAt { get; init; }
    public long BalanceInCents { get; init; }
    public string? Reference { get; init; }
}

public sealed record SubscriptionResult
{
    public long CustomerId { get; init; }
    public string CustomerReference { get; init; } = string.Empty;
    public SubscriptionInfo Subscription { get; init; } = new();
    public bool AlreadyExisted { get; init; }
}

public sealed record CustomerSubscriptions
{
    public bool CustomerExists { get; init; }
    public long? CustomerId { get; init; }
    public string CustomerReference { get; init; } = string.Empty;
    public IReadOnlyList<SubscriptionInfo> Subscriptions { get; init; } = Array.Empty<SubscriptionInfo>();
}

public sealed record SubscriptionCustomer
{
    public string Reference { get; init; } = string.Empty;
    public string Email { get; init; } = string.Empty;
    public string FirstName { get; init; } = string.Empty;
    public string LastName { get; init; } = string.Empty;
}
