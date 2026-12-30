namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to, as returned by <c>GET /api/subscription-plans</c>.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}
