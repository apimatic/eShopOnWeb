namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to. <see cref="Handle"/> is the stable identifier;
/// the billing system's numeric ids are not stable and are deliberately not exposed.
/// </summary>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit);
