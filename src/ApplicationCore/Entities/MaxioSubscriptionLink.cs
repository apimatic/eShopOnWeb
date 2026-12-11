using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public enum SubscriptionLinkStatus
{
    /// <summary>Claim taken; Maxio calls in flight or not yet settled.</summary>
    Claiming = 0,
    /// <summary>Subscription exists at Maxio and its id is recorded.</summary>
    Active = 1,
    /// <summary>A write's outcome could not be determined; a later re-read settles it.</summary>
    Unknown = 2,
}

/// <summary>
/// Maps an eShopOnWeb user to their Maxio subscription. The primary key (UserId) is the
/// duplicate-prevention claim: only one row, hence one subscription, per shopper.
/// </summary>
public class MaxioSubscriptionLink
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public SubscriptionLinkStatus Status { get; set; }
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }

    // Last-known snapshot, used only as a stale fallback when Maxio cannot be read.
    public string? SnapshotState { get; set; }
    public string? SnapshotPlanName { get; set; }
    public long? SnapshotPriceInCents { get; set; }
    public DateTimeOffset? SnapshotNextBillingAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
