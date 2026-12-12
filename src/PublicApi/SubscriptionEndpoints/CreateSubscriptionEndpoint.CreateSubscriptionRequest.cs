namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The handle of the plan to subscribe to, as returned by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}
