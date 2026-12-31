using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>Time limits of the subscribe flow.</summary>
public record BillingTimings
{
    /// <summary>Total time a request may spend on reads before anything is written.</summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>How long a duplicate request waits for the request that got there first.</summary>
    public TimeSpan DuplicateWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan DuplicatePollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// How long a claim blocks others before it may be taken over. Must exceed the longest a single
    /// request can take, or a slow request would lose its claim while it is still writing.
    /// </summary>
    public TimeSpan ClaimLease { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromMinutes(1);
}
