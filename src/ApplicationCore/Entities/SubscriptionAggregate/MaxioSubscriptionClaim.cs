using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public class MaxioSubscriptionClaim
{
    public string UserIdentity { get; private set; } = string.Empty;
    public string PlanHandle { get; private set; } = string.Empty;
    public string Reference { get; private set; } = string.Empty;
    public int? MaxioSubscriptionId { get; private set; }
    public string State { get; private set; } = MaxioClaimStates.Claimed;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private MaxioSubscriptionClaim()
    {
    }

    public MaxioSubscriptionClaim(string userIdentity, string planHandle, string reference)
    {
        UserIdentity = userIdentity;
        PlanHandle = planHandle;
        Reference = reference;
        State = MaxioClaimStates.Claimed;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public void MarkReady(int maxioSubscriptionId)
    {
        MaxioSubscriptionId = maxioSubscriptionId;
        State = MaxioClaimStates.Ready;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void MarkUnknown()
    {
        State = MaxioClaimStates.Unknown;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
