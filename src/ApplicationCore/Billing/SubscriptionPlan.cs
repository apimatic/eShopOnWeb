namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan offered by the billing system.
/// </summary>
/// <param name="Currency">ISO currency code, or null when the billing system could not supply it.</param>
/// <param name="RequiresPaymentMethod">True when the plan cannot be started without a payment method on file.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod);
