namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The handle of the plan to subscribe to (one of GET /api/subscription-plans). Optional —
    /// blank subscribes to the store's default plan. The caller can never supply a Maxio
    /// customer or subscription id; the customer is the caller's own, ensured server-side.
    /// </summary>
    public string? PlanHandle { get; set; }
}