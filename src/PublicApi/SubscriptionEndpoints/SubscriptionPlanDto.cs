using Microsoft.eShopWeb.Infrastructure.Maxio.Models;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (Maxio product) as exposed by the subscription API.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }

    public string Name { get; set; } = string.Empty;

    /// <summary>The stable handle used to subscribe (POST /api/subscriptions).</summary>
    public string Handle { get; set; } = string.Empty;

    public string? Description { get; set; }

    public long PriceInCents { get; set; }

    /// <summary>The recurring price as a decimal amount (e.g. 299.00).</summary>
    public decimal Price { get; set; }

    public int Interval { get; set; }

    /// <summary>"month" or "day".</summary>
    public string? IntervalUnit { get; set; }

    public bool HasTrial { get; set; }

    public long? TrialPriceInCents { get; set; }

    public int? TrialInterval { get; set; }

    public string? TrialIntervalUnit { get; set; }

    /// <summary>Whether a payment method is required to subscribe to this plan.</summary>
    public bool RequiresPaymentMethod { get; set; }

    public bool Taxable { get; set; }

    public static SubscriptionPlanDto FromMaxio(MaxioProduct product) => new SubscriptionPlanDto
    {
        Id = product.Id,
        Name = product.Name ?? string.Empty,
        Handle = product.Handle ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents / 100m,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        HasTrial = product.TrialInterval is > 0,
        TrialPriceInCents = product.TrialPriceInCents,
        TrialInterval = product.TrialInterval,
        TrialIntervalUnit = product.TrialIntervalUnit,
        RequiresPaymentMethod = product.RequireCreditCard,
        Taxable = product.Taxable,
    };
}