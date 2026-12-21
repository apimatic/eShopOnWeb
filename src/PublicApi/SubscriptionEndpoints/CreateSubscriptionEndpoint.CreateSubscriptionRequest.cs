namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The Maxio product handle to subscribe to. When omitted, the highest-priced active
    /// plan from <c>GET /api/subscription-plans</c> is used.
    /// </summary>
    public string? PlanHandle { get; set; }
}
