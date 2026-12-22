using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) exposed by the subscription-plans endpoint.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public bool? Taxable { get; set; }
    public bool RequireCreditCard { get; set; }

    public static SubscriptionPlanDto FromMaxio(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle ?? string.Empty,
        Name = product.Name ?? string.Empty,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Price = product.PriceInCents is long cents ? cents / 100m : null,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        Taxable = product.Taxable,
        RequireCreditCard = product.RequireCreditCard ?? false
    };
}