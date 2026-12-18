using System;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class UserSubscription : BaseEntity
{
    public string UserReference { get; private set; } = string.Empty;
    public int MaxioCustomerId { get; private set; }
    public int MaxioSubscriptionId { get; private set; }
    public string PlanHandle { get; private set; } = string.Empty;
    public string PlanName { get; private set; } = string.Empty;
    public long PriceInCents { get; private set; }
    public string State { get; private set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private UserSubscription()
    {
    }

    public UserSubscription(
        string userReference,
        int maxioCustomerId,
        int maxioSubscriptionId,
        string planHandle,
        string planName,
        long priceInCents,
        string state,
        DateTimeOffset? nextBillingAt,
        DateTimeOffset createdAt)
    {
        UserReference = userReference;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        PlanHandle = planHandle;
        PlanName = planName;
        PriceInCents = priceInCents;
        State = state;
        NextBillingAt = nextBillingAt;
        CreatedAt = createdAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    public void UpdateFromMaxio(
        int maxioCustomerId,
        string planHandle,
        string planName,
        long priceInCents,
        string state,
        DateTimeOffset? nextBillingAt)
    {
        MaxioCustomerId = maxioCustomerId;
        PlanHandle = planHandle;
        PlanName = planName;
        PriceInCents = priceInCents;
        State = state;
        NextBillingAt = nextBillingAt;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
