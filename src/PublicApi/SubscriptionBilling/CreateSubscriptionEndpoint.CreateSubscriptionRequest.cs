namespace Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}
