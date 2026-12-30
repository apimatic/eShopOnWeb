namespace Microsoft.eShopWeb.Infrastructure.Identity;

using System;

/// <summary>
/// Durable duplicate claim and provider reference for an eShop user's plan enrollment.
/// </summary>
public sealed class MaxioSubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string ProductHandle { get; set; } = string.Empty;
    public string Reference { get; set; } = string.Empty;
    public int? SubscriptionId { get; set; }
    public bool IsComplete { get; set; }
    public DateTime? LastCheckedAtUtc { get; set; }
}
