using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

public class UserSubscription : BaseEntity
{
#pragma warning disable CS8618 // Required by Entity Framework
    private UserSubscription()
    {
    }
#pragma warning restore CS8618

    public UserSubscription(
        string userId,
        int maxioCustomerId,
        int maxioSubscriptionId,
        string planHandle,
        string planName,
        string subscriptionReference)
    {
        UserId = userId;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        PlanHandle = planHandle;
        PlanName = planName;
        SubscriptionReference = subscriptionReference;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public string UserId { get; private set; }
    public int MaxioCustomerId { get; private set; }
    public int MaxioSubscriptionId { get; private set; }
    public string PlanHandle { get; private set; }
    public string PlanName { get; private set; }
    public string SubscriptionReference { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void Update(int maxioCustomerId, int maxioSubscriptionId, string planName)
    {
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        PlanName = planName;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
