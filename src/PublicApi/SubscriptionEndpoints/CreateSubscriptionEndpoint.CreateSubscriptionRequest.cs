namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : ShopperRequest
{
    /// <summary>Handle of the plan to subscribe to (one returned by GET api/subscription-plans).</summary>
    public string PlanHandle { get; set; } = string.Empty;
}
