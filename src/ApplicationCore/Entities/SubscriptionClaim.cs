using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// A local record of an eShopOnWeb user's subscription to a Maxio plan.
/// The primary key is deterministic, so an attempt to claim the same
/// (user, plan) twice is refused by the store even when it is in memory.
/// </summary>
public class SubscriptionClaim
{
    public string Id { get; set; } = string.Empty;
    public string UserKey { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public string? PlanName { get; set; }
    public long? PriceInCents { get; set; }
    public string? IntervalUnit { get; set; }
    public int? Interval { get; set; }
    public string? State { get; set; }
    public DateTimeOffset? NextBillingAt { get; set; }
    public string Status { get; set; } = SubscriptionClaimStatus.Pending;
    public string? FailureReason { get; set; }
    public DateTimeOffset CreatedAtUtc { get; set; }
    public DateTimeOffset? CompletedAtUtc { get; set; }
}

public static class SubscriptionClaimStatus
{
    public const string Pending = "Pending";
    public const string Active = "Active";
    public const string Unknown = "Unknown";
    public const string Released = "Released";
}
