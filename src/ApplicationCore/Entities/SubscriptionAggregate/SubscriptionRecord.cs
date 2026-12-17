using System;
using Microsoft.eShopWeb.ApplicationCore.Interfaces;
using Microsoft.eShopWeb.ApplicationCore.Models;

namespace Microsoft.eShopWeb.ApplicationCore.Entities.SubscriptionAggregate;

public class SubscriptionRecord : BaseEntity, IAggregateRoot
{
    private SubscriptionRecord()
    {
    }

    public SubscriptionRecord(string userIdentity, SubscriptionDetails details)
    {
        UserIdentity = userIdentity;
        CreatedAt = details.CreatedAt ?? DateTimeOffset.UtcNow;
        UpdatedAt = DateTimeOffset.UtcNow;
        UpdateFrom(details);
    }

    public string UserIdentity { get; private set; } = string.Empty;
    public int MaxioCustomerId { get; private set; }
    public int MaxioSubscriptionId { get; private set; }
    public string ProductHandle { get; private set; } = string.Empty;
    public string ProductName { get; private set; } = string.Empty;
    public string State { get; private set; } = string.Empty;
    public int PriceInCents { get; private set; }
    public string? Currency { get; private set; }
    public DateTimeOffset? NextAssessmentAt { get; private set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; private set; }
    public string? Reference { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    public void UpdateFrom(SubscriptionDetails details)
    {
        MaxioCustomerId = details.CustomerId;
        MaxioSubscriptionId = details.Id;
        ProductHandle = details.ProductHandle;
        ProductName = details.ProductName;
        State = details.State;
        PriceInCents = details.PriceInCents;
        Currency = details.Currency;
        NextAssessmentAt = details.NextAssessmentAt;
        CurrentPeriodEndsAt = details.CurrentPeriodEndsAt;
        Reference = details.Reference;
        UpdatedAt = DateTimeOffset.UtcNow;
    }
}
