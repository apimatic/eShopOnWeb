using System;
using Ardalis.GuardClauses;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.BillingAggregate;

public class MaxioSubscriptionLink : BaseEntity, IAggregateRoot
{
    public string UserId { get; private set; }
    public long MaxioCustomerId { get; private set; }
    public long MaxioSubscriptionId { get; private set; }
    public string ProductHandle { get; private set; }
    public string? SubscriptionReference { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

#pragma warning disable CS8618 // Required by Entity Framework
    private MaxioSubscriptionLink() { }
#pragma warning restore CS8618

    public MaxioSubscriptionLink(
        string userId,
        long maxioCustomerId,
        long maxioSubscriptionId,
        string productHandle,
        string? subscriptionReference)
    {
        Guard.Against.NullOrEmpty(userId, nameof(userId));
        Guard.Against.NegativeOrZero(maxioCustomerId, nameof(maxioCustomerId));
        Guard.Against.NegativeOrZero(maxioSubscriptionId, nameof(maxioSubscriptionId));

        UserId = userId;
        MaxioCustomerId = maxioCustomerId;
        MaxioSubscriptionId = maxioSubscriptionId;
        ProductHandle = productHandle ?? string.Empty;
        SubscriptionReference = subscriptionReference;
        CreatedAt = DateTimeOffset.UtcNow;
        UpdatedAt = CreatedAt;
    }

    public void Touch()
    {
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
