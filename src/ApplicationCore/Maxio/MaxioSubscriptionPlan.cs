namespace Microsoft.eShopWeb.ApplicationCore.Maxio;

/// <summary>
/// A subscribable plan, backed by a product in the configured Maxio product family.
/// </summary>
public sealed record MaxioSubscriptionPlan
{
    /// <summary>
    /// Maxio product id. Note: numeric ids are not stable across Maxio site re-seeds; the handle is.
    /// </summary>
    public required long Id { get; init; }

    /// <summary>
    /// Maxio product handle — stable identifier used to subscribe.
    /// </summary>
    public required string Handle { get; init; }

    public required string Name { get; init; }

    public string? Description { get; init; }

    /// <summary>
    /// Recurring price in integer cents.
    /// </summary>
    public required long PriceInCents { get; init; }

    /// <summary>
    /// Numerical billing interval (e.g. 1), coupled with <see cref="IntervalUnit"/>.
    /// </summary>
    public required int Interval { get; init; }

    /// <summary>
    /// Billing interval unit: <c>month</c> or <c>day</c>.
    /// </summary>
    public required string IntervalUnit { get; init; }

    /// <summary>
    /// Site currency code (e.g. USD).
    /// </summary>
    public required string Currency { get; init; }

    /// <summary>
    /// Whether a payment profile is required to subscribe to this plan.
    /// </summary>
    public bool RequireCreditCard { get; init; }

    /// <summary>
    /// One-time setup fee in cents, if any.
    /// </summary>
    public long? InitialChargeInCents { get; init; }

    /// <summary>
    /// Trial price in cents, if the plan has a trial.
    /// </summary>
    public long? TrialPriceInCents { get; init; }
}