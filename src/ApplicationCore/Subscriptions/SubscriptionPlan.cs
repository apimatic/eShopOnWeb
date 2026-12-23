namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan a shopper can subscribe to. The billing system owns the catalog;
/// this is a read-only view of it.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    int Interval,
    string IntervalUnit,
    int? TrialInterval,
    string? TrialIntervalUnit,
    long? SetupFeeInCents,
    bool RequiresPaymentMethod);
