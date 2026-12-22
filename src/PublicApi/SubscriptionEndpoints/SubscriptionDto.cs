using System;
using Microsoft.eShopWeb.Infrastructure.Maxio.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription as exposed by the subscription API: the plan, its price, its state and the
/// next billing date.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>The Maxio subscription state, e.g. "active", "trialing", "past_due", "canceled".</summary>
    public string State { get; set; } = string.Empty;

    /// <summary>The eShopOnWeb-generated reference stored on the Maxio subscription.</summary>
    public string? Reference { get; set; }

    public string PlanName { get; set; } = string.Empty;

    public string PlanHandle { get; set; } = string.Empty;

    public long PriceInCents { get; set; }

    /// <summary>The recurring price as a decimal amount (e.g. 299.00).</summary>
    public decimal Price { get; set; }

    public int Interval { get; set; }

    /// <summary>"month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>The next date billing will be attempted (Maxio next_assessment_at).</summary>
    public DateTimeOffset? NextBillingAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? ExpiresAt { get; set; }

    /// <summary>The outstanding balance on the subscription, in cents (relevant for invoice/remittance billing).</summary>
    public long BalanceInCents { get; set; }

    public string? CancellationMessage { get; set; }

    public static SubscriptionDto FromMaxio(MaxioSubscription subscription)
    {
        var product = subscription.Product;
        var priceInCents = subscription.ProductPriceInCents ?? product?.PriceInCents ?? 0;

        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            Reference = subscription.Reference,
            PlanName = product?.Name ?? string.Empty,
            PlanHandle = product?.Handle ?? string.Empty,
            PriceInCents = priceInCents,
            Price = priceInCents / 100m,
            Interval = product?.Interval ?? 0,
            IntervalUnit = product?.IntervalUnit,
            NextBillingAt = subscription.NextAssessmentAt ?? subscription.CurrentPeriodEndsAt,
            CurrentPeriodStartsAt = subscription.CurrentPeriodStartedAt,
            CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt,
            ActivatedAt = subscription.ActivatedAt,
            ExpiresAt = subscription.ExpiresAt,
            BalanceInCents = subscription.BalanceInCents,
            CancellationMessage = subscription.CancellationMessage,
        };
    }
}