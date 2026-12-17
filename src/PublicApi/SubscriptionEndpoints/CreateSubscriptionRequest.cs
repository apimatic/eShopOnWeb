namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
    public long? PlanId { get; set; }
    public string? ProductHandle { get; set; }
    public long? ProductId { get; set; }
}
