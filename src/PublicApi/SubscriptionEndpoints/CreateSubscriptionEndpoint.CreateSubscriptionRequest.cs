namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The handle of the plan to subscribe to — one of those returned by <c>GET api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}
