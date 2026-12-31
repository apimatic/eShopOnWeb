namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    long? SetupFeeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit);
