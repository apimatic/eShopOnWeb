using System;

namespace Microsoft.eShopWeb.Infrastructure.Maxio;

/// <summary>The time limits of the billing flows, in one place. Tests shorten them.</summary>
internal sealed record BillingTimings
{
    /// <summary>Everything a GET endpoint may spend on Maxio calls, retries included.</summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>All reads and waiting of a subscribe. Its writes are bounded separately and never cut off by the caller.</summary>
    public TimeSpan SubscribeBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>How long to look up the result of a write whose response never arrived.</summary>
    public TimeSpan SettleBudget { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>How long a duplicate request waits for the one that holds the claim.</summary>
    public TimeSpan ClaimWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan ClaimPollInterval { get; init; } = TimeSpan.FromMilliseconds(500);

    /// <summary>
    /// Age at which an unsettled claim counts as abandoned. Must stay well above
    /// <see cref="MaxioGateway.WriteTimeout"/> plus <see cref="SettleBudget"/>.
    /// </summary>
    public TimeSpan ClaimLease { get; init; } = TimeSpan.FromMinutes(2);
}
