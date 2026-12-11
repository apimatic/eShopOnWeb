using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// One subscription of a user to a plan. The composite primary key (UserId, PlanHandle) is the
/// duplicate-prevention claim, written before Maxio is called.
/// </summary>
public class SubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    /// <summary>Deterministic reference sent to Maxio; used to find the subscription after an unknown outcome.</summary>
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public ClaimStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }

    public static string BuildReference(string userId, string planHandle) => $"eshop:{userId}:{planHandle}";
}
