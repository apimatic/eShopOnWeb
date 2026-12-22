using System;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A Maxio subscription as seen by the eShopOnWeb shopper.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Current state, e.g. active, trialing, past_due, canceled, expired.</summary>
    public string? State { get; set; }

    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long? PlanPriceInCents { get; set; }
    public int? PlanInterval { get; set; }
    public string? PlanIntervalUnit { get; set; }

    /// <summary>
    /// The next date the subscription is billed — the end of the current recurring period,
    /// i.e. when the next regularly scheduled charge attempt occurs (Maxio: current_period_ends_at).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    /// <summary>When payment capture will be tried or retried (may differ from <see cref="NextBillingDate"/> after a failed renewal).</summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartedAt { get; set; }
    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }
    public DateTimeOffset? CreatedAt { get; set; }

    public long? BalanceInCents { get; set; }
    public string? PaymentCollectionMethod { get; set; }
    public string? Currency { get; set; }

    public long? CustomerId { get; set; }

    /// <summary>The eShopOnWeb user id this subscription belongs to (stored as the Maxio customer reference).</summary>
    public string? CustomerReference { get; set; }

    public static SubscriptionDto FromSubscription(MaxioSubscription subscription) => new SubscriptionDto
    {
        Id = subscription.Id,
        State = subscription.State,
        PlanHandle = subscription.Product?.Handle,
        PlanName = subscription.Product?.Name,
        PlanPriceInCents = subscription.ProductPriceInCents ?? subscription.Product?.PriceInCents,
        PlanInterval = subscription.Product?.Interval,
        PlanIntervalUnit = subscription.Product?.IntervalUnit,
        NextBillingDate = subscription.CurrentPeriodEndsAt,
        NextAssessmentAt = subscription.NextAssessmentAt,
        CurrentPeriodStartedAt = subscription.CurrentPeriodStartedAt,
        CurrentPeriodEndsAt = subscription.CurrentPeriodEndsAt,
        CreatedAt = subscription.CreatedAt,
        BalanceInCents = subscription.BalanceInCents,
        PaymentCollectionMethod = subscription.PaymentCollectionMethod,
        Currency = subscription.Currency,
        CustomerId = subscription.Customer?.Id,
        CustomerReference = subscription.Customer?.Reference
    };
}