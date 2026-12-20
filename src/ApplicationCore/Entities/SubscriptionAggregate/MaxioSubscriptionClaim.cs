using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

/// <summary>
/// App-owned claim that serialises Maxio subscription creation for one identity and plan.
/// A primary-key conflict on this claim is what stops a double-click from reaching Maxio twice;
/// Maxio's own per-call Idempotency-Key header is not a deduplication key.
/// </summary>
public sealed class MaxioSubscriptionClaim : IAggregateRoot
{
    private MaxioSubscriptionClaim()
    {
    }

    public MaxioSubscriptionClaim(string claimKey, string userKey, string planHandle, DateTimeOffset createdAtUtc)
    {
        ClaimKey = claimKey;
        UserKey = userKey;
        PlanHandle = planHandle;
        CreatedAtUtc = createdAtUtc;
    }

    public string ClaimKey { get; private set; } = string.Empty;
    public string UserKey { get; private set; } = string.Empty;
    public string PlanHandle { get; private set; } = string.Empty;
    public int MaxioSubscriptionId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
    public string Status { get; private set; } = SubscriptionClaimStatus.Pending;

    public void Complete(int maxioSubscriptionId)
    {
        MaxioSubscriptionId = maxioSubscriptionId;
        Status = SubscriptionClaimStatus.Confirmed;
    }

    public void MarkUnknown() => Status = SubscriptionClaimStatus.Unknown;
}
