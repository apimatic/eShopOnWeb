using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>The time bounds of the subscription flow, kept in one place.</summary>
public sealed class SubscriptionServiceOptions
{
    /// <summary>Everything one inbound request may spend talking to the billing provider.</summary>
    public TimeSpan RequestBudget { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// A separate allowance for re-reading the provider after a write whose outcome is unknown - the
    /// request budget may be the very thing that expired.
    /// </summary>
    public TimeSpan ReconcileTimeout { get; init; } = TimeSpan.FromSeconds(10);

    /// <summary>
    /// How long an unfinished claim is left alone before another request may settle it. Longer than
    /// <see cref="RequestBudget"/> plus <see cref="ReconcileTimeout"/>, so a live holder is never overtaken.
    /// </summary>
    public TimeSpan ClaimStaleAfter { get; init; } = TimeSpan.FromSeconds(60);

    /// <summary>How long a duplicate request waits for the request that got there first.</summary>
    public TimeSpan DuplicateWait { get; init; } = TimeSpan.FromSeconds(8);

    public TimeSpan DuplicatePollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}
