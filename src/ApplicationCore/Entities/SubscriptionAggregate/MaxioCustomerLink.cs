using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum ClaimStatus
{
    /// <summary>Claim taken; the Maxio call has not been settled yet.</summary>
    InProgress = 0,
    Completed = 1,
    /// <summary>The Maxio call's connection failed and the re-read could not settle it.</summary>
    Unknown = 2
}

/// <summary>
/// Links an eShopOnWeb user to their Maxio customer. The primary key (UserId) is the claim that
/// stops a second concurrent request from creating a second Maxio customer.
/// </summary>
public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public ClaimStatus Status { get; set; }
    public int? MaxioCustomerId { get; set; }
    public DateTime CreatedUtc { get; set; }
}

/// <summary>
/// Claim of one subscription per (user, plan). The composite primary key stops a double-click
/// from creating two Maxio subscriptions.
/// </summary>
public class MaxioSubscriptionClaim
{
    public string UserId { get; set; } = string.Empty;
    public string PlanHandle { get; set; } = string.Empty;
    public ClaimStatus Status { get; set; }
    /// <summary>Deterministic Maxio subscription reference, used to reconcile unknown outcomes.</summary>
    public string Reference { get; set; } = string.Empty;
    public int? MaxioSubscriptionId { get; set; }
    public DateTime CreatedUtc { get; set; }
}
