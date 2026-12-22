using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (a Maxio product) available for subscription.
/// </summary>
public class SubscriptionPlanDto
{
    public int Id { get; set; }

    public string? Handle { get; set; }

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (e.g. cents).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price as a decimal amount.</summary>
    public decimal Price { get; set; }

    /// <summary>Numerical billing interval, e.g. 1 with unit "month".</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit: "month" or "day".</summary>
    public string IntervalUnit { get; set; } = string.Empty;

    /// <summary>One-time charge collected at signup, if any.</summary>
    public long? InitialChargeInCents { get; set; }

    /// <summary>Whether a payment method is required to subscribe to this plan.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public static SubscriptionPlanDto FromPlan(SubscriptionPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.PriceInCents / 100m,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        InitialChargeInCents = plan.InitialChargeInCents,
        RequireCreditCard = plan.RequireCreditCard,
        Taxable = plan.Taxable
    };
}