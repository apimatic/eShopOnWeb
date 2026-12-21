using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public enum SubscriptionClaimStatus
{
    InProgress = 0,
    Completed = 1,
    Unknown = 2
}

/// <summary>
/// Durable claim taken BEFORE any Maxio write for a (user, plan) pair. The primary key is the
/// deterministic subscription reference, so a second concurrent request is refused by the store.
/// </summary>
public class SubscriptionClaim
{
    public string SubscriptionReference { get; set; } = string.Empty;
    public string CustomerReference { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public SubscriptionClaimStatus Status { get; set; }
    public int? MaxioCustomerId { get; set; }
    public int? MaxioSubscriptionId { get; set; }
    public DateTime CreatedAtUtc { get; set; }
    public DateTime UpdatedAtUtc { get; set; }
}
