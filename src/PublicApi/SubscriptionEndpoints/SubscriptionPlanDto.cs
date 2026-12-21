namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// One subscribable plan: a product of the configured Maxio product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>The plan handle — pass it to POST /api/subscriptions to subscribe.</summary>
    public string? Handle { get; set; }

    public string? Name { get; set; }

    public string? Description { get; set; }

    /// <summary>The plan's price in cents for one <see cref="Interval"/> × <see cref="IntervalUnit"/>.</summary>
    public long? PriceInCents { get; set; }

    public int? Interval { get; set; }

    /// <summary>Wire value of the billing interval unit (e.g. "month").</summary>
    public string? IntervalUnit { get; set; }

    public long? TrialPriceInCents { get; set; }

    /// <summary>Whether subscribing requires capturing a credit card (false for the seeded demo plans).</summary>
    public bool? RequireCreditCard { get; set; }

    public bool? Taxable { get; set; }
}