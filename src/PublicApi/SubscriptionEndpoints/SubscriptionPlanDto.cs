namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by the configured Maxio product family.
/// Mirrors the subset of the Maxio Product (plan) model that shoppers need when choosing a plan.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Maxio product id. Note: numeric ids can change when a sandbox site is re-seeded; handles are stable.</summary>
    public long Id { get; set; }

    /// <summary>Stable handle used to subscribe to this plan (POST /api/subscriptions).</summary>
    public string? Handle { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>Recurring price in the site currency, in cents.</summary>
    public int PriceInCents { get; set; }

    /// <summary>Recurring price in the site currency, as a decimal (PriceInCents / 100).</summary>
    public decimal Price { get; set; }

    /// <summary>Billing interval length, e.g. 1.</summary>
    public int? Interval { get; set; }

    /// <summary>Billing interval unit, e.g. "month" or "year".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>One-time setup fee in cents, when the plan has one.</summary>
    public int? InitialChargeInCents { get; set; }

    public int? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    /// <summary>True when taxes are assessed on this plan.</summary>
    public bool Taxable { get; set; }

    /// <summary>True when Maxio requires a credit card on file for subscriptions to this plan.</summary>
    public bool RequireCreditCard { get; set; }

    /// <summary>Handle of the product family (container) this plan belongs to.</summary>
    public string? ProductFamilyHandle { get; set; }

    /// <summary>Name of the product family this plan belongs to.</summary>
    public string? ProductFamilyName { get; set; }
}