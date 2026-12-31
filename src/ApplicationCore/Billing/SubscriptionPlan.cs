namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>A recurring plan that shoppers can subscribe to.</summary>
/// <param name="Price">Recurring amount in major units (e.g. dollars) charged every interval.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal? Price,
    int? Interval,
    string? IntervalUnit,
    bool RequiresPaymentMethod);
