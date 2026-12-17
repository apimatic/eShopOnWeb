namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public string? ProductHandle { get; set; }
    public int? PlanId { get; set; }
    public int? ProductId { get; set; }
    public string? PricePointHandle { get; set; }
    public int? PricePointId { get; set; }
}
