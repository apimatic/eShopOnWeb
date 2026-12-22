namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request body for POST /api/subscriptions.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The handle of the plan to subscribe to (as returned by
    /// GET /api/subscription-plans). Required.
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;
}