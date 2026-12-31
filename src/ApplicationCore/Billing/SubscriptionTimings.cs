using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>How long the subscription flow waits, and for what.</summary>
public record SubscriptionTimings
{
    /// <summary>Total time one request may spend reading from the provider, retries included.</summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Total time spent finding out what became of a write whose response was lost.</summary>
    public TimeSpan SettleBudget { get; init; } = TimeSpan.FromSeconds(6);

    public int SettleAttempts { get; init; } = 3;
    public TimeSpan SettleDelay { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a duplicate request waits for the request that is already doing the work.</summary>
    public TimeSpan ClaimWait { get; init; } = TimeSpan.FromSeconds(15);
    public TimeSpan ClaimPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// When an unfinished claim counts as abandoned. Must exceed the longest a live request can hold one.
    /// </summary>
    public TimeSpan ClaimLease { get; init; } = TimeSpan.FromMinutes(2);
}
