using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan (Maxio product) available for enrollment.
/// </summary>
public class SubscriptionPlanDto
{
    public long ProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string? Name { get; set; }
    public string? Description { get; set; }

    /// <summary>Recurring price in the smallest currency unit (cents).</summary>
    public long PriceInCents { get; set; }

    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }

    /// <summary>Human-readable price summary, e.g. "299.00 / 1 month".</summary>
    public string PriceDisplay { get; set; } = string.Empty;

    /// <summary>True when the plan is configured to require a credit card at signup.</summary>
    public bool RequiresCreditCard { get; set; }

    public static SubscriptionPlanDto FromProduct(MaxioProduct product) => new SubscriptionPlanDto
    {
        ProductId = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        PriceDisplay = $"{product.PriceInCents / 100m:0.00} / {product.Interval} {product.IntervalUnit}",
        RequiresCreditCard = product.RequireCreditCard || product.RequestCreditCard
    };
}