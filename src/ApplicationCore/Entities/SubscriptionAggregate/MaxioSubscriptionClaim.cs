using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// Claim + record for "user X subscribes to plan Y". The composite primary key (BuyerId, PlanHandle)
/// is the duplicate guard: a double-click's second claim is refused by the store before Maxio is called.
/// </summary>
public class MaxioSubscriptionClaim
{
    private MaxioSubscriptionClaim() { }

    public MaxioSubscriptionClaim(string buyerId, string planHandle, string reference)
    {
        BuyerId = buyerId;
        PlanHandle = planHandle;
        Reference = reference;
        Status = ClaimStatus.Pending;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public string BuyerId { get; private set; } = null!;
    public string PlanHandle { get; private set; } = null!;
    /// <summary>The reference sent to Maxio on the subscription; used to reconcile.</summary>
    public string Reference { get; private set; } = null!;
    public int? MaxioSubscriptionId { get; private set; }
    public ClaimStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }

    public void MarkPending() => Status = ClaimStatus.Pending;
    public void MarkUnknown() => Status = ClaimStatus.Unknown;
    public void MarkRecorded(int subscriptionId)
    {
        MaxioSubscriptionId = subscriptionId;
        Status = ClaimStatus.Recorded;
    }
}
