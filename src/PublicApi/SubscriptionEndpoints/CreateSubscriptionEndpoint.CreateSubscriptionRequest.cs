namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to — one of the handles returned by
    /// <c>GET /api/subscription-plans</c>. A handle outside the configured product family
    /// is rejected before any Maxio write.
    /// </summary>
    public string? PlanHandle { get; set; }
}