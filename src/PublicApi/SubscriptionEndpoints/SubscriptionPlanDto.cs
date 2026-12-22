using System.Collections.Generic;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscription plan offered by the configured Maxio product family (a Maxio product
/// together with its price points).
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }
    public string? Description { get; set; }
    public bool Taxable { get; set; }
    public bool RequireCreditCard { get; set; }

    /// <summary>Legacy product-level recurring price, in decimal units; null when the plan is priced through price points only.</summary>
    public decimal? Price { get; set; }

    /// <summary>Legacy product-level billing interval; null when the plan is priced through price points only.</summary>
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }

    public List<SubscriptionPricePointDto> PricePoints { get; set; } = new List<SubscriptionPricePointDto>();

    public static SubscriptionPlanDto FromPlan(SubscriptionPlanInfo plan)
    {
        var product = plan.Product;
        var dto = new SubscriptionPlanDto
        {
            Id = product.Id,
            Name = product.Name,
            Handle = product.Handle,
            Description = product.Description,
            Taxable = product.Taxable,
            RequireCreditCard = product.RequireCreditCard,
            Price = product.PriceInCents is long priceInCents ? priceInCents / 100m : null,
            Interval = product.Interval,
            IntervalUnit = product.IntervalUnit
        };

        foreach (var pricePoint in plan.PricePoints)
        {
            dto.PricePoints.Add(SubscriptionPricePointDto.FromPricePoint(pricePoint));
        }

        return dto;
    }
}

/// <summary>
/// One price point of a <see cref="SubscriptionPlanDto"/>.
/// </summary>
public class SubscriptionPricePointDto
{
    public long Id { get; set; }
    public string? Name { get; set; }
    public string? Handle { get; set; }

    /// <summary>Recurring price in decimal units (Maxio reports integer cents).</summary>
    public decimal Price { get; set; }

    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public decimal? TrialPrice { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }

    public static SubscriptionPricePointDto FromPricePoint(MaxioPricePoint pricePoint)
    {
        return new SubscriptionPricePointDto
        {
            Id = pricePoint.Id,
            Name = pricePoint.Name,
            Handle = pricePoint.Handle,
            Price = pricePoint.PriceInCents / 100m,
            Interval = pricePoint.Interval,
            IntervalUnit = pricePoint.IntervalUnit,
            TrialPrice = pricePoint.TrialPriceInCents is long trialPriceInCents ? trialPriceInCents / 100m : null,
            TrialInterval = pricePoint.TrialInterval,
            TrialIntervalUnit = pricePoint.TrialIntervalUnit
        };
    }
}