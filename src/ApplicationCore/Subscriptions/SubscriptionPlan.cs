namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A subscription plan that a shopper can enroll in. Backed by a billable
/// product in the billing system (e.g. a Maxio product in the configured product family).
/// </summary>
public class SubscriptionPlan
{
    /// <summary>
    /// Stable handle used to identify the plan when subscribing.
    /// </summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>
    /// Recurring price in the smallest currency unit (cents).
    /// </summary>
    public long PriceInCents { get; set; }

    /// <summary>
    /// Numeric billing interval (used together with <see cref="IntervalUnit"/>).
    /// </summary>
    public int Interval { get; set; }

    /// <summary>
    /// Unit of the billing interval, e.g. "month" or "day".
    /// </summary>
    public string IntervalUnit { get; set; } = string.Empty;
}