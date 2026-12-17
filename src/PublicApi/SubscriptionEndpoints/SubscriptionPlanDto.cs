using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
    public int ProductFamilyId { get; set; }
    public string ProductFamilyHandle { get; set; } = string.Empty;
    public string ProductFamilyName { get; set; } = string.Empty;
    public int? ProductPricePointId { get; set; }
    public string? ProductPricePointName { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            Id = plan.Id,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.PriceInCents / 100m,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            TrialInterval = plan.TrialInterval,
            TrialIntervalUnit = plan.TrialIntervalUnit,
            TrialPriceInCents = plan.TrialPriceInCents,
            RequireCreditCard = plan.RequireCreditCard,
            Taxable = plan.Taxable,
            ProductFamilyId = plan.ProductFamilyId,
            ProductFamilyHandle = plan.ProductFamilyHandle,
            ProductFamilyName = plan.ProductFamilyName,
            ProductPricePointId = plan.ProductPricePointId,
            ProductPricePointName = plan.ProductPricePointName
        };
    }
}
