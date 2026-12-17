using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public class MaxioSubscriptionClaim
{
#pragma warning disable CS8618 // Required by Entity Framework
    private MaxioSubscriptionClaim() { }
#pragma warning restore CS8618

    public MaxioSubscriptionClaim(string userId, string reference, string planHandle, DateTimeOffset createdAt)
    {
        UserId = userId;
        Reference = reference;
        PlanHandle = planHandle;
        Status = MaxioClaimStatus.Pending;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public string UserId { get; private set; }
    public string Reference { get; private set; }
    public string PlanHandle { get; private set; }
    public int? MaxioSubscriptionId { get; private set; }
    public MaxioClaimStatus Status { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void MarkCompleted(int maxioSubscriptionId, string planHandle, DateTimeOffset now)
    {
        MaxioSubscriptionId = maxioSubscriptionId;
        PlanHandle = planHandle;
        Status = MaxioClaimStatus.Completed;
        UpdatedAt = now;
    }

    public void MarkUnknown(DateTimeOffset now)
    {
        Status = MaxioClaimStatus.Unknown;
        UpdatedAt = now;
    }
}
