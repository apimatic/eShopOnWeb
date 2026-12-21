using System;

namespace Microsoft.eShopWeb.Infrastructure.Identity;

/// <summary>
/// A durable claim taken BEFORE a Maxio write, so a second caller is refused by the primary key
/// (UserId, ClaimKey) before it can reach Maxio. Lives in the identity store beside the user records.
/// </summary>
public class MaxioClaim
{
    public const string StatusPending = "Pending";
    public const string StatusCompleted = "Completed";
    public const string StatusUnknown = "Unknown";

    public const string CustomerKey = "customer";
    public static string SubscriptionKey(string planHandle) => $"subscription:{planHandle}";

    public string UserId { get; set; } = string.Empty;
    public string ClaimKey { get; set; } = string.Empty;
    /// <summary>Maxio customer id or subscription id once known.</summary>
    public int? MaxioId { get; set; }
    public string Status { get; set; } = StatusPending;
    public DateTime ClaimedAtUtc { get; set; } = DateTime.UtcNow;
}
