namespace Microsoft.eShopWeb.ApplicationCore.Entities.Billing;

/// <summary>
/// A subscription plan (a Maxio product inside the configured product family)
/// that a shopper can enroll in.
/// </summary>
public class SubscriptionPlan
{
    public long Id { get; set; }

    /// <summary>
    /// Stable API handle for the plan (Maxio product handle). Preferred over
    /// <see cref="Id"/> for subscriptions because handles survive catalog re-seeds.
    /// </summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price of the plan, in integer cents.</summary>
    public long PriceInCents { get; set; }

    /// <summary>Numerical length of the billing interval (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Unit of the billing interval: <c>month</c> or <c>day</c>.</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>Whether a payment method is required to enroll in this plan.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    /// <summary>One-time up-front charge, in integer cents, if any.</summary>
    public long? InitialChargeInCents { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }
}