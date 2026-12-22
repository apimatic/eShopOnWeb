using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlanEndpoints;

/// <summary>
/// A subscribable Maxio plan exposed through the subscription-plans endpoint.
/// </summary>
public class SubscriptionPlanDto
{
    public int Id { get; set; }
    public string Handle { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public int PriceInCents { get; set; }
    public int Interval { get; set; }
    public string? IntervalUnit { get; set; }
    public int? PricePointId { get; set; }
    public string? PricePointHandle { get; set; }
    public bool RequiresCreditCard { get; set; }

    public static SubscriptionPlanDto FromModel(MaxioProduct product) => new()
    {
        Id = product.Id,
        Handle = product.Handle,
        Name = product.Name,
        Description = product.Description,
        PriceInCents = product.PriceInCents,
        Interval = product.Interval,
        IntervalUnit = product.IntervalUnit,
        PricePointId = product.ProductPricePointId,
        PricePointHandle = product.ProductPricePointHandle,
        RequiresCreditCard = product.RequireCreditCard,
    };
}