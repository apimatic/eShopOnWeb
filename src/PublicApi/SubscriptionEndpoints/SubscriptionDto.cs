using System;
using Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A recurring subscription held by the authenticated user.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Billing state, e.g. active, trialing, past_due, canceled.</summary>
    public string State { get; set; } = string.Empty;

    public long CustomerId { get; set; }

    public string? Reference { get; set; }

    public long? ProductId { get; set; }

    public string? ProductHandle { get; set; }

    public string? ProductName { get; set; }

    /// <summary>Recurring amount, in integer cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring amount as a decimal (same value as PriceInCents / 100).</summary>
    public decimal Price { get; set; }

    public int Interval { get; set; }

    /// <summary>Billing interval unit: month or day.</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>How payment is collected, e.g. remittance (invoiced) or automatic.</summary>
    public string PaymentCollectionMethod { get; set; } = string.Empty;

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }

    /// <summary>When the next regularly scheduled charge attempt occurs.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public static SubscriptionDto From(UserSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        CustomerId = subscription.CustomerId,
        Reference = subscription.Reference,
        ProductId = subscription.ProductId,
        ProductHandle = subscription.ProductHandle,
        ProductName = subscription.ProductName,
        PriceInCents = subscription.PriceInCents,
        Price = subscription.PriceInCents / 100m,
        Interval = subscription.Interval,
        IntervalUnit = subscription.IntervalUnit,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        NextBillingDate = subscription.NextBillingDate,
        ActivatedAt = subscription.ActivatedAt,
        ExpiresAt = subscription.ExpiresAt,
        CreatedAt = subscription.CreatedAt,
        UpdatedAt = subscription.UpdatedAt
    };
}