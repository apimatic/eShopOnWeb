namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? ProductHandle { get; set; }
    public string? PlanHandle { get; set; }
}
