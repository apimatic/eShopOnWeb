using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Claim taken before a subscribe call reaches Maxio. The composite primary key
/// (BuyerId, ProductFamilyHandle) makes the store refuse a second concurrent/duplicate claim.
/// Maxio remains the system of record for the subscription itself.
/// </summary>
public class SubscriptionClaim
{
    public const string Pending = "Pending";
    public const string Completed = "Completed";

    public string BuyerId { get; set; } = string.Empty;
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public string Status { get; set; } = Pending;
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public DateTimeOffset CreatedAt { get; set; } = DateTimeOffset.UtcNow;
}
