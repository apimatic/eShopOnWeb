using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A shopper's subscription, as held by Maxio (the billing system of record).
/// </summary>
public class SubscriptionDto
{
    public int SubscriptionId { get; set; }

    /// <summary>The app-generated reference the subscription was created with.</summary>
    public string? Reference { get; set; }

    /// <summary>Maxio subscription state wire value (e.g. "active", "pending", "canceled").</summary>
    public string? State { get; set; }

    public string? PlanHandle { get; set; }
    public string? PlanName { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string? Currency { get; set; }

    /// <summary>
    /// When the next regularly scheduled attempted charge will occur
    /// (Maxio <c>current_period_ends_at</c>).
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    /// <summary>
    /// When the next assessment occurs; usually tracks <see cref="NextBillingDate"/>,
    /// diverging on retry (Maxio <c>next_assessment_at</c>).
    /// </summary>
    public DateTimeOffset? NextAssessmentAt { get; set; }
}