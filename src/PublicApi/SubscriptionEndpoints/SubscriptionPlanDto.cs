using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// A subscribable plan (Maxio product) exposed by the API.
/// </summary>
public class SubscriptionPlanDto
{
    public long Id { get; set; }
    public string? Handle { get; set; }
    public string? Name { get; set; }
    public string? Description { get; set; }
    public long PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public long? TrialPriceInCents { get; set; }
    public long? InitialChargeInCents { get; set; }
    public bool RequireCreditCard { get; set; }
    public bool Taxable { get; set; }
    public string? ProductFamilyHandle { get; set; }

    public static SubscriptionPlanDto FromPlan(MaxioPlan plan) => new()
    {
        Id = plan.Id,
        Handle = plan.Handle,
        Name = plan.Name,
        Description = plan.Description,
        PriceInCents = plan.PriceInCents,
        Interval = plan.Interval,
        IntervalUnit = plan.IntervalUnit,
        TrialPriceInCents = plan.TrialPriceInCents,
        InitialChargeInCents = plan.InitialChargeInCents,
        RequireCreditCard = plan.RequireCreditCard,
        Taxable = plan.Taxable,
        ProductFamilyHandle = plan.ProductFamily?.Handle
    };
}