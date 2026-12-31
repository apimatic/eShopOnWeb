namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The <c>handle</c> of a plan from <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}
