using Microsoft.eShopWeb.ApplicationCore.Subscription;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanDto
{
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public long? PriceInCents { get; set; }
    public decimal? Price { get; set; }
    public int? Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
    public int? TrialInterval { get; set; }
    public string? TrialIntervalUnit { get; set; }
    public int? ExpirationInterval { get; set; }
    public string? ExpirationIntervalUnit { get; set; }
    public bool? RequireCreditCard { get; set; }
    public bool? Taxable { get; set; }

    public static SubscriptionPlanDto From(SubscriptionPlanInfo plan) => new()
    {
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Price = plan.Price,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        TrialPriceInCents = plan.TrialPriceInCents,
        TrialInterval = plan.TrialInterval,
        TrialIntervalUnit = plan.TrialIntervalUnit,
        ExpirationInterval = plan.ExpirationInterval,
        ExpirationIntervalUnit = plan.ExpirationIntervalUnit,
        RequireCreditCard = plan.RequireCreditCard,
        Taxable = plan.Taxable
    };
}
