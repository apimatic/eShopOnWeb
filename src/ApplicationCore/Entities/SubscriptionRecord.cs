using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities;

public class SubscriptionRecord : BaseEntity, IAggregateRoot
{
    private SubscriptionRecord()
    {
    }

    public SubscriptionRecord(
        string userId,
        string customerReference,
        long maxioCustomerId,
        long maxioSubscriptionId,
        string subscriptionReference,
        string productHandle,
        string productName,
        long priceInCents,
        string state,
        DateTimeOffset? nextBillingDate,
        DateTimeOffset createdAt)
    {
        UserId = userId;
        CustomerReference = customerReference;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        SubscriptionReference = subscriptionReference;
        ProductHandle = productHandle;
        ProductName = productName;
        PriceInCents = priceInCents;
        State = state;
        NextBillingDate = nextBillingDate;
        CreatedAt = createdAt;
        UpdatedAt = createdAt;
    }

    public string UserId { get; private set; } = string.Empty;
    public string CustomerReference { get; private set; } = string.Empty;
    public long MaxioCustomerId { get; private set; }
    public long MaxioSubscriptionId { get; private set; }
    public string SubscriptionReference { get; private set; } = string.Empty;
    public string ProductHandle { get; private set; } = string.Empty;
    public string ProductName { get; private set; } = string.Empty;
    public long PriceInCents { get; private set; }
    public string State { get; private set; } = string.Empty;
    public DateTimeOffset? NextBillingDate { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void Update(
        string customerReference,
        long maxioCustomerId,
        string subscriptionReference,
        string productHandle,
        string productName,
        long priceInCents,
        string state,
        DateTimeOffset? nextBillingDate,
        DateTimeOffset updatedAt)
    {
        CustomerReference = customerReference;
        MaxioCustomerId = maxioCustomerId;
        SubscriptionReference = subscriptionReference;
        ProductHandle = productHandle;
        ProductName = productName;
        PriceInCents = priceInCents;
        State = state;
        NextBillingDate = nextBillingDate;
        UpdatedAt = updatedAt;
    }
}
