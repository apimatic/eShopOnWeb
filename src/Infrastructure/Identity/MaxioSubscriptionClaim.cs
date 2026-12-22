using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Claim row guaranteeing one Maxio subscription per (user, plan) pair.
/// <see cref="ClaimKey"/> ("{userId}:{productHandle}") is the primary key, so the store refuses the
/// second claim of a double-clicked Subscribe before any call reaches Maxio (a duplicate-key
/// rejection the in-memory provider enforces, unlike a unique index).
/// <see cref="Reference"/> is the deterministic value sent to Maxio on enrollment
/// (Subscriptions.CreateSubscription) and searched by the reconciliation re-read
/// (Subscriptions.FindSubscription) when a write's outcome is unknown.
/// </summary>
public class MaxioSubscriptionClaim
{
    /// <summary>"{userId}:{productHandle}" — primary key.</summary>
    public string ClaimKey { get; set; } = null!;

    /// <summary>Deterministic Maxio subscription reference for this claim.</summary>
    public string Reference { get; set; } = null!;

    /// <summary>Maxio subscription id; set once the claim reaches <see cref="MaxioClaimState.Done"/>.</summary>
    public int? SubscriptionId { get; set; }

    public MaxioClaimState State { get; set; } = MaxioClaimState.Pending;

    public DateTime CreatedAtUtc { get; set; }

    /// <summary>When the row was last touched; a stale Pending row is taken over by a later caller.</summary>
    public DateTime UpdatedAtUtc { get; set; }
}