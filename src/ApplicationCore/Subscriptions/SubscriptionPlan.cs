namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan offered by the billing system. <see cref="Handle"/> is the stable identifier.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string? Currency,
    int Interval,
    string IntervalUnit,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? SetupFeeInCents,
    bool RequiresPaymentMethod);
