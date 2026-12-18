using Microsoft.eShopWeb.ApplicationCore.Models.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public long ProductId { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public decimal Price { get; set; }
    public string FormattedPrice { get; set; } = string.Empty;
    public string? Currency { get; set; }
    public int Interval { get; set; }
    public string IntervalUnit { get; set; } = string.Empty;
    public bool RequiresCreditCard { get; set; }
    public bool Taxable { get; set; }
    public long? DefaultPricePointId { get; set; }
    public string? DefaultPricePointHandle { get; set; }

    public static SubscriptionPlanDto FromModel(SubscriptionPlan plan)
    {
        return new SubscriptionPlanDto
        {
            ProductId = plan.ProductId,
            Handle = plan.Handle,
            Name = plan.Name,
            Description = plan.Description,
            PriceInCents = plan.PriceInCents,
            Price = plan.Price,
            FormattedPrice = plan.FormattedPrice,
            Currency = plan.Currency,
            Interval = plan.Interval,
            IntervalUnit = plan.IntervalUnit,
            RequiresCreditCard = plan.RequiresCreditCard,
            Taxable = plan.Taxable,
            DefaultPricePointId = plan.DefaultPricePointId,
            DefaultPricePointHandle = plan.DefaultPricePointHandle
        };
    }
}
