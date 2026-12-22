namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>
/// A subscribable plan, as exposed by the subscription-plans endpoint.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Numeric id of the plan in Maxio.</summary>
    public long Id { get; set; }

    /// <summary>Display name of the plan.</summary>
    public string Name { get; set; } = string.Empty;

    /// <summary>
    /// Stable API handle of the plan — pass this as the productHandle when subscribing.
    /// </summary>
    public string? Handle { get; set; }

    public string? Description { get; set; }

    /// <summary>Recurring price in the minor units of the site currency (cents).</summary>
    public long? PriceInCents { get; set; }

    /// <summary>Numeric billing interval (e.g. 1).</summary>
    public int? Interval { get; set; }

    /// <summary>Billing interval unit ("month" or "day").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>One-time setup fee in minor units, if any.</summary>
    public long? InitialChargeInCents { get; set; }

    /// <summary>Trial price in minor units, if the plan has a trial.</summary>
    public long? TrialPriceInCents { get; set; }

    /// <summary>Whether Maxio is configured to require a credit card for this plan.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }
}