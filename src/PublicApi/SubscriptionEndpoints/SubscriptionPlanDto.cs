using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (Maxio product) offered for purchase.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long PriceInCents { get; set; }

    /// <summary>Recurring price as a decimal amount (PriceInCents / 100).</summary>
    public decimal Price { get; set; }

    /// <summary>Numerical billing interval (e.g. 1).</summary>
    public int Interval { get; set; }

    /// <summary>Billing interval unit: "month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    /// <summary>One-time up-front charge, if any.</summary>
    public long? InitialChargeInCents { get; set; }

    /// <summary>Trial price, if the plan has a trial.</summary>
    public long? TrialPriceInCents { get; set; }

    /// <summary>Whether a payment method is required to subscribe.</summary>
    public bool RequireCreditCard { get; set; }

    public bool Taxable { get; set; }

    public static SubscriptionPlanDto FromProduct(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        InitialChargeInCents = product.InitialChargeInCents,
        TrialPriceInCents = product.TrialPriceInCents,
        RequireCreditCard = product.RequireCreditCard,
        Taxable = product.Taxable
    };
}