using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Time bounds of the subscription flows. They are code-level defaults (not configuration keys); tests
/// shorten them.
/// </summary>
public sealed class SubscriptionServiceSettings
{
    /// <summary>The whole inbound request — every provider call it makes — must finish within this.</summary>
    public TimeSpan RequestBudget { get; init; } = TimeSpan.FromSeconds(25);

    /// <summary>
    /// Reserved for re-reading the provider after a write whose outcome is unknown. Deliberately separate
    /// from <see cref="RequestBudget"/>, whose expiry may be what interrupted the write.
    /// </summary>
    public TimeSpan ReconcileBudget { get; init; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// An unconfirmed claim older than this was abandoned by its holder (crash, restart) and may be taken
    /// over. Must exceed <see cref="RequestBudget"/> + <see cref="ReconcileBudget"/>.
    /// </summary>
    public TimeSpan ClaimAbandonedAfter { get; init; } = TimeSpan.FromSeconds(45);

    /// <summary>How long a duplicate request waits for the request that holds the claim to finish.</summary>
    public TimeSpan SettlementWait { get; init; } = TimeSpan.FromSeconds(10);

    public TimeSpan SettlementPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
}
