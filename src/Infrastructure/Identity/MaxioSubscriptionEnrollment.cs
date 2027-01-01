using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

public enum MaxioEnrollmentStatus
{
    Provisioning = 0,
    NeedsReconciliation = 1,
    Complete = 2
}

/// <summary>
/// Durable idempotency and recovery record for one eShop user and Maxio plan.
/// </summary>
public sealed class MaxioSubscriptionEnrollment
{
    public int Id { get; set; }
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public int? CustomerId { get; set; }
    public int? SubscriptionId { get; set; }
    public DateTimeOffset? SubscriptionCreateStartedAt { get; set; }
    public DateTimeOffset? LeaseExpiresAt { get; set; }
    public MaxioEnrollmentStatus Status { get; set; }
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset UpdatedAt { get; set; }
}
