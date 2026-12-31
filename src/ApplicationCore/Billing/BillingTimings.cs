using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// The time limits of the billing flows, in one place.
/// </summary>
public class BillingTimings
{
    /// <summary>Everything a read endpoint may spend.</summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Everything a subscribe request may spend before it sends its final write.</summary>
    public TimeSpan SubscribeBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>What a write may spend finding out whether it landed after its response was lost.</summary>
    public TimeSpan SettleBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long a claim keeps others out. It must outlast the slowest write plus its settling, because a claim
    /// past this age that the provider knows nothing about is treated as "never happened".
    /// </summary>
    public TimeSpan ClaimLease { get; init; } = TimeSpan.FromMinutes(2);

    /// <summary>How long a duplicate request waits for the request holding the claim.</summary>
    public TimeSpan DuplicateWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan DuplicatePollInterval { get; init; } = TimeSpan.FromMilliseconds(300);

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromMinutes(1);
}
