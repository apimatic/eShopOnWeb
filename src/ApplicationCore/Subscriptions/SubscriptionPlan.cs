namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to, as defined by the billing system.
/// </summary>
/// <param name="Currency">ISO currency code, or null when the billing system could not supply it.</param>
/// <param name="RequiresPaymentMethod">
/// True when the plan cannot be started without a stored payment method, which this application does not collect.
/// </param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    decimal? SetupFee,
    decimal? TrialPrice,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequiresPaymentMethod);
