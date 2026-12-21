using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Local record of a Maxio subscription owned by an eShopOnWeb user.
/// Maxio remains the system of record; this entity is the local index used
/// to make subscribe requests idempotent and to find subscriptions quickly.
/// </summary>
public class UserSubscription : BaseEntity, IAggregateRoot
{
    private UserSubscription()
    {
    }

    public UserSubscription(string userId, string planHandle, int maxioCustomerId, int maxioSubscriptionId)
    {
        if (string.IsNullOrWhiteSpace(userId)) throw new ArgumentException("A user id is required.", nameof(userId));
        if (string.IsNullOrWhiteSpace(planHandle)) throw new ArgumentException("A plan handle is required.", nameof(planHandle));

        UserId = userId;
        PlanHandle = planHandle;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        CreatedAtUtc = DateTimeOffset.UtcNow;
    }

    public string UserId { get; private set; } = string.Empty;
    public string PlanHandle { get; private set; } = string.Empty;
    public int MaxioCustomerId { get; private set; }
    public int MaxioSubscriptionId { get; private set; }
    public DateTimeOffset CreatedAtUtc { get; private set; }
}
