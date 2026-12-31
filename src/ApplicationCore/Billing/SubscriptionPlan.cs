namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to. Money is in whole currency units.
/// </summary>
/// <param name="Handle">Stable identifier used to subscribe; numeric provider ids are deliberately not exposed.</param>
/// <param name="RequiresPaymentMethod">The plan cannot be subscribed to without a payment method on file.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string Currency,
    int Interval,
    string IntervalUnit,
    decimal SetupFee,
    int? TrialInterval,
    string? TrialIntervalUnit,
    decimal? TrialPrice,
    bool RequiresPaymentMethod);
