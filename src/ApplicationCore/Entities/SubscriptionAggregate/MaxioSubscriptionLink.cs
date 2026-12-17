using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public class MaxioSubscriptionLink : BaseEntity, IAggregateRoot
{
    public string UserId { get; private set; } = string.Empty;
    public string SubscriptionReference { get; private set; } = string.Empty;
    public int MaxioCustomerId { get; private set; }
    public int MaxioSubscriptionId { get; private set; }
    public string PlanHandle { get; private set; } = string.Empty;
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private MaxioSubscriptionLink()
    {
    }

    public MaxioSubscriptionLink(
        string userId,
        string subscriptionReference,
        int maxioCustomerId,
        int maxioSubscriptionId,
        string planHandle)
    {
        UserId = userId;
        SubscriptionReference = subscriptionReference;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        PlanHandle = planHandle;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public void Update(int maxioCustomerId, int maxioSubscriptionId, string planHandle)
    {
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        PlanHandle = planHandle;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
