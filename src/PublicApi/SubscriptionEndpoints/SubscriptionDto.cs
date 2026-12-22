using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription held by the caller.
/// </summary>
public class SubscriptionDto
{
    public int? Id { get; set; }
    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }

    /// <summary>Subscription state wire value (e.g. "active"); null when the provider omitted it.</summary>
    public string? State { get; set; }

    public long? PriceInCents { get; set; }
    public string? Currency { get; set; }

    /// <summary>
    /// Next billing date — the provider's <c>current_period_ends_at</c>. The Maxio
    /// <c>Subscription</c> model has no <c>next_billing_at</c> field; the current period end
    /// is the next date the subscription bills (decision recorded in
    /// maxio-advanced-billing-plan.md §6).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    /// <summary>The app-supplied subscription reference.</summary>
    public string? Reference { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }
}