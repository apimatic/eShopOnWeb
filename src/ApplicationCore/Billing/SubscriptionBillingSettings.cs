using System;

namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// Provider-neutral tuning for the subscription flow.
/// </summary>
public class SubscriptionBillingSettings
{
    /// <summary>Total time budget for a read request (plans, my subscriptions), across every billing call it makes.</summary>
    public TimeSpan ReadBudget { get; set; } = TimeSpan.FromSeconds(30);

    /// <summary>Total time budget for a subscribe request, across every billing call it makes.</summary>
    public TimeSpan SubscribeBudget { get; set; } = TimeSpan.FromSeconds(60);

    /// <summary>
    /// How long an in-flight claim blocks a second request for the same customer/subscription. Must exceed
    /// <see cref="SubscribeBudget"/> so a live request is never taken over; after it expires a stuck claim
    /// (crashed process) is taken over and reconciled against the billing system before any new write.
    /// </summary>
    public TimeSpan ClaimLease { get; set; } = TimeSpan.FromMinutes(2);
}
