namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to, as returned by GET /api/subscription-plans.
    /// When omitted, the first plan offered by the configured catalog is used.
    /// </summary>
    public string? PlanHandle { get; set; }
}