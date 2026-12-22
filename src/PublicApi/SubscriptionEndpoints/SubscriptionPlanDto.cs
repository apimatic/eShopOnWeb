using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by the eShopOnWeb catalog (Maxio product inside the
/// configured product family).
/// </summary>
public class SubscriptionPlanDto
{
    /// <summary>Maxio product id.</summary>
    public long Id { get; set; }

    /// <summary>Stable Maxio handle used to subscribe to this plan (e.g. "eshop-pro").</summary>
    public string Handle { get; set; } = string.Empty;

    public string Name { get; set; } = string.Empty;

    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public int PriceInCents { get; set; }

    /// <summary>Billing interval magnitude (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit (e.g. "month").</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>Whether Maxio requires a payment method for this plan.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public static SubscriptionPlanDto FromMaxio(MaxioPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        RequireCreditCard = plan.RequireCreditCard,
        Taxable = plan.Taxable
    };
}