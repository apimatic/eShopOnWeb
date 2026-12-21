using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A claim that reserves a single subscription attempt for one user and one plan.
/// The primary key is the deterministic Maxio subscription reference, so a double-click
/// is refused by the store before a second write can reach Maxio.
/// </summary>
public class SubscriptionClaim
{
    public string Id { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public string CustomerReference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public int? SubscriptionId { get; set; }

    public string Status { get; set; } = SubscriptionClaimStatus.Pending;

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    public string? State { get; set; }

    public DateTimeOffset? NextBillingAt { get; set; }

    public string? LastError { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; }
}

public static class SubscriptionClaimStatus
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Unknown = "Unknown";
}
