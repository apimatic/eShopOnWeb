using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// Durable per-user/per-plan enrollment guard and mapping to a Maxio subscription.
/// </summary>
public sealed class MaxioSubscriptionEnrollment
{
    public const string InProgress = "in_progress";
    public const string Failed = "failed";
    public const string Succeeded = "succeeded";

    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string SubscriptionReference { get; set; } = string.Empty;
    public long? MaxioCustomerId { get; set; }
    public long? MaxioSubscriptionId { get; set; }
    public string State { get; set; } = InProgress;
    public Guid LeaseToken { get; set; }
    public DateTime LeaseExpiresAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}

