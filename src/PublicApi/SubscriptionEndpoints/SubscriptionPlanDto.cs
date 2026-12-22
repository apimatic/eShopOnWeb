namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan exposed by the eShopOnWeb API (backed by a Maxio product).
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price formatted for display, e.g. "$299.00".</summary>
    public string? FormattedPrice { get; set; }

    /// <summary>Numerical billing interval, e.g. 1.</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit: "month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Trial price in cents, when the plan has a trial.</summary>
    public long? TrialPriceInCents { get; set; }

    /// <summary>Whether a payment profile is required at signup.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public string? ProductFamilyHandle { get; set; }
}