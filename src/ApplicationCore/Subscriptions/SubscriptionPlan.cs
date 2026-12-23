namespace Microsoft.eShopWeb.ApplicationCore.Subscriptions;

/// <summary>
/// A recurring plan that can be subscribed to, as published by the billing system.
/// The handle is the stable identifier; numeric billing-system ids are deliberately not exposed.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    long PriceInCents,
    string Currency,
    int Interval,
    string IntervalUnit,
    long InitialChargeInCents,
    int? TrialInterval,
    string? TrialIntervalUnit,
    bool RequiresPaymentMethod);
