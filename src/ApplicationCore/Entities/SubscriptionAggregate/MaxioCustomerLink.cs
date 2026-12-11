using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public enum ClaimStatus
{
    /// <summary>Claimed locally; the provider write is not confirmed yet (or its outcome is unknown).</summary>
    Pending = 0,
    /// <summary>The provider id is known and recorded.</summary>
    Completed = 1
}

/// <summary>
/// Links an eShopOnWeb user to its Maxio customer. The primary key (UserId) is the duplicate-prevention
/// claim: the store refuses a second claim for the same user.
/// </summary>
public class MaxioCustomerLink
{
    public string UserId { get; set; } = string.Empty;
    public int? MaxioCustomerId { get; set; }
    public ClaimStatus Status { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
}
