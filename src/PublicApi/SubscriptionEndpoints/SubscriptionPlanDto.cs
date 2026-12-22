namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) in the configured product family.
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>
    /// Maxio product id. Numeric ids are not stable across Maxio site re-seeds;
    /// use <see cref="Handle"/> for stable references.
    /// </summary>
    public long Id { get; set; }

    /// <summary>
    /// Stable Maxio product handle — the value to pass as <c>planHandle</c> when subscribing.
    /// </summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>
    /// Recurring price in integer cents.
    /// </summary>
    public long PriceInCents { get; set; }

    /// <summary>
    /// Numerical billing interval (e.g. 1), coupled with <see cref="IntervalUnit"/>.
    /// </summary>
    public int Interval { get; set; }

    /// <summary>
    /// Billing interval unit: <c>month</c> or <c>day</c>.
    /// </summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>
    /// Site currency code (e.g. USD).
    /// </summary>
    public string Currency { get; set; } = string.Empty;

    /// <summary>
    /// Whether a payment profile is required to subscribe to this plan.
    /// </summary>
    public bool RequireCreditCard { get; set; }

    /// <summary>
    /// One-time setup fee in cents, if any.
    /// </summary>
    public long? InitialChargeInCents { get; set; }

    /// <summary>
    /// Trial price in cents, if the plan has a trial.
    /// </summary>
    public long? TrialPriceInCents { get; set; }
}