namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request to subscribe the authenticated user to a plan.
/// </summary>
public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, e.g. "eshop-pro".
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;

    /// <summary>
    /// Populated by the endpoint from the verified JWT (the caller's identity). The setter is
    /// internal, so a client-supplied value can never be bound from the request body.
    /// </summary>
    public string? CallerEmail { get; internal set; }
}