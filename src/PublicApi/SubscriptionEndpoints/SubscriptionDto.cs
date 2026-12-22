using System;
using Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A customer's subscription to a plan, as reported by Maxio.
/// </summary>
public class SubscriptionDto
{
    /// <summary>Maxio subscription id.</summary>
    public long Id { get; set; }

    /// <summary>
    /// Maxio subscription state (e.g. "active", "trialing", "canceled").
    /// </summary>
    public string State { get; set; } = string.Empty;

    /// <summary>Handle of the subscribed plan.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Name of the subscribed plan.</summary>
    public string? PlanName { get; set; }

    /// <summary>Recurring price of the subscription, in cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>
    /// Date of the next scheduled billing event (end of the current period).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public static SubscriptionDto FromMaxio(MaxioSubscription subscription)
    {
        return new SubscriptionDto
        {
            Id = subscription.Id,
            State = subscription.State ?? string.Empty,
            PlanHandle = subscription.Product?.Handle,
            PlanName = subscription.Product?.Name,
            PriceInCents = subscription.ProductPriceInCents,
            NextBillingDate = subscription.CurrentPeriodEndsAt,
            CreatedAt = subscription.CreatedAt
        };
    }
}