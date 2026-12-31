namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan shoppers can subscribe to, as defined in the billing system's catalog.
/// </summary>
/// <param name="Handle">Stable identifier of the plan. Numeric billing ids are not stable, so they are never exposed.</param>
/// <param name="Currency">ISO currency code, or null when the billing system could not report it.</param>
/// <param name="IntervalUnit">"day" or "month"; combined with <paramref name="Interval"/> it gives the billing period.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    decimal? SetupFee,
    PlanTrial? Trial,
    bool RequiresPaymentMethod);

public record PlanTrial(decimal Price, int Interval, string IntervalUnit);
