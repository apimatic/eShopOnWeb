using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// An eShopOnWeb shopper's subscription as represented in Maxio.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Maxio subscription state: active, trialing, past_due, canceled, etc.</summary>
    public string? State { get; set; }

    public string? Reference { get; set; }
    public string? ProductHandle { get; set; }
    public string? ProductName { get; set; }

    /// <summary>Recurring amount of the subscribed plan, in cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring amount of the subscribed plan, as a decimal.</summary>
    public decimal Price { get; set; }

    /// <summary>Outstanding balance on the subscription, in cents.</summary>
    public long BalanceInCents { get; set; }

    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }

    /// <summary>End of the current billing period — when the next charge is due.</summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    /// <summary>When payment capture will be (re)attempted; tracks NextBillingDate unless retried.</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
    public DateTimeOffset? ActivatedAt { get; set; }
    public DateTimeOffset? ExpiresAt { get; set; }
    public DateTimeOffset? TrialEndedAt { get; set; }
    public DateTimeOffset? CanceledAt { get; set; }

    public static SubscriptionDto FromSubscription(MaxioSubscription subscription) => new()
    {
        Id = subscription.Id,
        State = subscription.State,
        Reference = subscription.Reference,
        ProductHandle = subscription.Product?.Handle,
        ProductName = subscription.Product?.Name,
        PriceInCents = subscription.ProductPriceInCents,
        Price = subscription.ProductPriceInCents / 100m,
        BalanceInCents = subscription.BalanceInCents,
        CurrentPeriodStartsAt = subscription.CurrentPeriodStartsAt,
        NextBillingDate = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CreatedAt = subscription.CreatedAt,
        ActivatedAt = subscription.ActivatedAt,
        ExpiresAt = subscription.ExpiresAt,
        TrialEndedAt = subscription.TrialEndedAt,
        CanceledAt = subscription.CanceledAt
    };
}