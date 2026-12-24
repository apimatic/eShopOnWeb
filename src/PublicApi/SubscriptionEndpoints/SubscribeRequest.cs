namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan returned by GET /api/subscription-plans.
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;
}