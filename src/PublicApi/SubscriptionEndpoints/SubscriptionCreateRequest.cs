namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscriptionCreateRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (see GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}
