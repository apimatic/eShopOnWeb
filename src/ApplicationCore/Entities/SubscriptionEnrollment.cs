using System;
using Microsoft.eShopWeb.ApplicationCore.Billing;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class SubscriptionEnrollment : BaseEntity, IAggregateRoot
{
    private SubscriptionEnrollment()
    {
    }

    public SubscriptionEnrollment(string userId, int maxioCustomerId, BillingSubscription subscription)
    {
        UserId = userId;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = subscription.Id;
        ProductHandle = subscription.ProductHandle;
        State = subscription.State;
        NextBillingAt = subscription.NextBillingDate;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public string UserId { get; private set; } = string.Empty;
    public int MaxioCustomerId { get; private set; }
    public int MaxioSubscriptionId { get; private set; }
    public string ProductHandle { get; private set; } = string.Empty;
    public string State { get; private set; } = string.Empty;
    public DateTimeOffset? NextBillingAt { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void UpdateFrom(BillingSubscription subscription)
    {
        State = subscription.State;
        NextBillingAt = subscription.NextBillingDate;
        if (!string.IsNullOrWhiteSpace(subscription.ProductHandle))
        {
            ProductHandle = subscription.ProductHandle;
        }
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
