using System;

namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>Time limits of the subscription flows.</summary>
public record SubscriptionTimings
{
    /// <summary>Budget for a whole read-only operation.</summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Budget for everything in a subscribe except a write already under way and settling its outcome.</summary>
    public TimeSpan SubscribeBudget { get; init; } = TimeSpan.FromSeconds(40);

    /// <summary>Budget for finding out whether a failed write was applied after all.</summary>
    public TimeSpan SettleBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a duplicate request waits for the first one to finish before it is turned away.</summary>
    public TimeSpan DuplicateWait { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan PollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Age after which an unfinished claim is considered abandoned. Must exceed the longest time a holder can
    /// spend on its write, so that a claim is never taken from a request that is still working.
    /// </summary>
    public TimeSpan ClaimExpiry { get; init; } = TimeSpan.FromMinutes(2);
}
