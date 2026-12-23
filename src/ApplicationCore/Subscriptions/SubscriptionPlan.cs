namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. <see cref="Handle"/> is the stable identifier;
/// the billing system's numeric ids are deliberately not exposed because they can be reassigned.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod,
    decimal? SetupFee,
    decimal? TrialPrice,
    int? TrialInterval,
    string? TrialIntervalUnit);
