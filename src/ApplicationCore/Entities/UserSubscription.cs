using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

/// <summary>
/// Local mapping between an eShopOnWeb identity user and their Maxio Advanced Billing
/// customer/subscription. Maxio remains the billing system of record; this entity is the
/// application-side cache of the subscription lifecycle for a user.
/// </summary>
public class UserSubscription : BaseEntity, IAggregateRoot
{
    public string UserId { get; private set; } = null!;
    public string PlanHandle { get; private set; } = null!;
    public long MaxioCustomerId { get; private set; }
    public long MaxioSubscriptionId { get; private set; }
    public string State { get; private set; } = null!;
    public int PriceInCents { get; private set; }
    public DateTimeOffset? NextBillingAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    protected UserSubscription() { }
#pragma warning restore CS8618

    public UserSubscription(
        string userId,
        string planHandle,
        long maxioCustomerId,
        long maxioSubscriptionId,
        string state,
        int priceInCents,
        DateTimeOffset? nextBillingAt)
    {
        UserId = userId;
        PlanHandle = planHandle;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        State = state;
        PriceInCents = priceInCents;
        NextBillingAt = nextBillingAt;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public void Update(string state, int priceInCents, DateTimeOffset? nextBillingAt)
    {
        State = state;
        PriceInCents = priceInCents;
        NextBillingAt = nextBillingAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}