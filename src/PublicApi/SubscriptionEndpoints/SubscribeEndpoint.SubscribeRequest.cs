namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated caller to a plan. The caller's identity comes from the JWT —
/// only the plan handle travels in the request.
/// </summary>
public class SubscribeRequest : BaseRequest
{
    /// <summary>The Maxio product handle of the plan to subscribe to (one offered by the configured family).</summary>
    public string PlanHandle { get; set; } = string.Empty;
}