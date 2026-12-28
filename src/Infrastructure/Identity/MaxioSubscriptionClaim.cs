using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable per-user/per-plan claim that prevents a repeated request from creating
/// a second subscription. ClaimId is a deterministic hash used as the primary key.
/// </summary>
public sealed class MaxioSubscriptionClaim
{
    public string ClaimId { get; set; } = string.Empty;

    public string UserId { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public string SubscriptionReference { get; set; } = string.Empty;

    public int? CustomerId { get; set; }

    public int? SubscriptionId { get; set; }

    public string Status { get; set; } = "Pending";

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    public int? Interval { get; set; }

    public string? IntervalUnit { get; set; }

    public string? SubscriptionState { get; set; }

    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset CreatedAtUtc { get; set; }

    public DateTimeOffset UpdatedAtUtc { get; set; }
}
