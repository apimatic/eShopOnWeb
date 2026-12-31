using System;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>Every time limit of the billing integration, in one place.</summary>
public record BillingTimings
{
    /// <summary>One attempt of a read; reads are retried.</summary>
    public TimeSpan ReadAttempt { get; init; } = TimeSpan.FromSeconds(8);

    /// <summary>All reads that serve one request, retries included.</summary>
    public TimeSpan ReadBudget { get; init; } = TimeSpan.FromSeconds(20);

    /// <summary>Optional data, which must not hold up the rest of the answer.</summary>
    public TimeSpan OptionalReadBudget { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>The single attempt of a write.</summary>
    public TimeSpan Write { get; init; } = TimeSpan.FromSeconds(15);

    /// <summary>Finding out what became of a write whose outcome is unknown.</summary>
    public TimeSpan SettleBudget { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan SettlePollInterval { get; init; } = TimeSpan.FromSeconds(1);

    /// <summary>How long a duplicate request waits for the one that owns the claim.</summary>
    public TimeSpan OwnerWait { get; init; } = TimeSpan.FromSeconds(15);

    public TimeSpan OwnerPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);

    /// <summary>
    /// Age at which a claim no longer has a live owner, and at which a record that is still absent
    /// at the provider is taken to have never been created. Must exceed Write + SettleBudget.
    /// </summary>
    public TimeSpan ClaimGrace { get; init; } = TimeSpan.FromMinutes(2);

    public TimeSpan SiteCache { get; init; } = TimeSpan.FromMinutes(5);
}
