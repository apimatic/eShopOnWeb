namespace Microsoft.eShopWeb.ApplicationCore.Billing;

/// <summary>
/// A recurring plan a shopper can subscribe to. Money is expressed in major units of <see cref="Currency"/>.
/// </summary>
/// <param name="Currency">ISO code, or null when the billing system could not tell.</param>
public record SubscriptionPlan(
    string Handle,
    string Name,
    string? Description,
    decimal Price,
    string? Currency,
    int Interval,
    string IntervalUnit,
    bool RequiresPaymentMethod)
{
    /// <summary>One-off charge taken at signup, when the plan has one.</summary>
    public decimal? SetupFee { get; init; }

    public PlanTrial? Trial { get; init; }
}

public record PlanTrial(decimal Price, int Interval, string IntervalUnit);
