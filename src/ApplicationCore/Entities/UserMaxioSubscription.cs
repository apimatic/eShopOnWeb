using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Maps an eShopOnWeb user's subscription intent for one plan to its Maxio subscription. The row is the
/// idempotency CLAIM for the subscribe write: it is inserted (and committed) BEFORE the Maxio
/// CreateSubscription call, and the store's composite primary key (UserId, PlanHandle) refuses a second
/// concurrent claim for the same user+plan.
/// While <see cref="MaxioSubscriptionId"/> is null the outcome is unknown (the write may still have
/// landed); it is settled by re-reading Maxio with the deterministic <see cref="Reference"/>
/// (FindSubscription), or swept by GET /api/my-subscriptions.
/// </summary>
public class UserMaxioSubscription
{
    public string UserId { get; private set; }

    /// <summary>The handle of the plan this claim subscribes to (part of the primary key).</summary>
    public string PlanHandle { get; private set; }

    /// <summary>Deterministic reference sent to Maxio (eshop-sub-{userId}-{planHandle}); the settlement lookup key.</summary>
    public string Reference { get; private set; }

    /// <summary>The Maxio subscription id, recorded once the provider has confirmed it. Null while the outcome is unknown.</summary>
    public int? MaxioSubscriptionId { get; private set; }

    public DateTimeOffset CreatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    public UserMaxioSubscription()
    {
    }
#pragma warning restore CS8618

    public UserMaxioSubscription(string userId, string planHandle, string reference)
    {
        UserId = userId;
        PlanHandle = planHandle;
        Reference = reference;
        CreatedAt = DateTimeOffset.UtcNow;
    }

    public void SetMaxioSubscriptionId(int maxioSubscriptionId)
    {
        MaxioSubscriptionId = maxioSubscriptionId;
    }
}