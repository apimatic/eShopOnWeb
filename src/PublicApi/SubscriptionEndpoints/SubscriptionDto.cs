using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>Subscription state in Maxio (e.g. "active", "trialing", "past_due", "canceled").</summary>
    public string State { get; set; } = string.Empty;

    public string? PlanHandle { get; set; }

    public string? PlanName { get; set; }

    public long? PriceInCents { get; set; }

    /// <summary>Next scheduled billing/charge date, if known.</summary>
    public DateTime? NextBillingDate { get; set; }

    public DateTime? CreatedAt { get; set; }

    public DateTime? ActivatedAt { get; set; }
}