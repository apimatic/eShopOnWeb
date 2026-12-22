namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan available for subscription. In Maxio Advanced Billing a plan
/// is a product belonging to the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Maxio product id. Informational only — Maxio reassigns numeric ids when a site is re-seeded; use <see cref="Handle"/> as the stable identifier.</summary>
    public long Id { get; set; }

    /// <summary>Stable plan handle; pass this as <c>productHandle</c> to <c>POST /api/subscriptions</c>.</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in cents (e.g. 29900 = $299.00).</summary>
    public int PriceInCents { get; set; }

    /// <summary>Billing interval length (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit (e.g. month).</summary>
    public string? IntervalUnit { get; set; }

    public bool Taxable { get; set; }
}