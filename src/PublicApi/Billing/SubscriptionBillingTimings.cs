using System;

namespace Microsoft.eShopWeb.PublicApi.Billing;

public class SubscriptionBillingTimings
{
    /// <summary>Ceiling for all billing provider calls made on behalf of one API request.</summary>
    public TimeSpan RequestBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>Extra time to find out what happened after a write whose answer was lost.</summary>
    public TimeSpan ReconcileBudget { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>How long a duplicate request waits for the first one to finish before answering 409.</summary>
    public TimeSpan PendingClaimWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan PendingClaimPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Age at which a claim is considered abandoned. Must exceed <see cref="RequestBudget"/> plus
    /// <see cref="ReconcileBudget"/> so that a request still running never loses its claim.
    /// </summary>
    public TimeSpan ClaimExpiry { get; init; } = TimeSpan.FromMinutes(2);
}
