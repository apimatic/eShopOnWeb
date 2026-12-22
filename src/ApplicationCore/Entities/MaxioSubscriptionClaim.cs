using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Duplicate-prevention claim for creating a Maxio subscription. The primary key IS the claim:
/// the deterministic subscription reference (customer reference + validated plan handle). Saved
/// BEFORE the CreateSubscription SDK call so a second concurrent caller is stopped by the store;
/// released when the provider refuses the call, kept and settled by re-read when the outcome is
/// ambiguous (connection failure after the provider may have acted).
/// </summary>
public class MaxioSubscriptionClaim
{
    /// <summary>
    /// The deterministic subscription reference sent to Maxio. Primary key — the store refuses
    /// a second claim with the same key.
    /// </summary>
    public string ClaimKey { get; set; } = string.Empty;

    /// <summary>
    /// Maxio subscription id, recorded after a successful (or settled) CreateSubscription call.
    /// </summary>
    public int? MaxioSubscriptionId { get; set; }

    /// <summary>
    /// Maxio subscription state (raw wire value, e.g. "active"), recorded with the id.
    /// </summary>
    public string? SubscriptionState { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }
}