using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by the app (a Maxio product inside the configured product family).
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>
    /// Stable plan handle used to subscribe (e.g. "eshop-pro").
    /// </summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    public int PriceInCents { get; set; }

    /// <summary>
    /// Billing interval magnitude (e.g. 1).
    /// </summary>
    public int Interval { get; set; }

    /// <summary>
    /// Billing interval unit (e.g. "month").
    /// </summary>
    public string? IntervalUnit { get; set; }

    public bool Taxable { get; set; }
}

/// <summary>
/// A customer subscription as recorded in Maxio.
/// </summary>
public class SubscriptionDto
{
    public long Id { get; set; }

    /// <summary>
    /// Maxio subscription state (e.g. "active", "canceled").
    /// </summary>
    public string? State { get; set; }

    public string? ProductHandle { get; set; }

    public string? ProductName { get; set; }

    public int PriceInCents { get; set; }

    public string? Currency { get; set; }

    /// <summary>
    /// Payment collection method (e.g. "remittance" = invoice billing).
    /// </summary>
    public string? PaymentCollectionMethod { get; set; }

    public DateTimeOffset? CreatedAt { get; set; }

    public DateTimeOffset? ActivatedAt { get; set; }

    public DateTimeOffset? CurrentPeriodStartsAt { get; set; }

    public DateTimeOffset? CurrentPeriodEndsAt { get; set; }

    /// <summary>
    /// The date the subscription is next billed (Maxio "next_assessment_at").
    /// </summary>
    public DateTimeOffset? NextBillingDate { get; set; }

    public DateTimeOffset? CanceledAt { get; set; }
}