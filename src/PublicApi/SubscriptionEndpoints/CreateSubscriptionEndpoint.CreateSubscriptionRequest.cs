namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The POST /api/subscriptions request body. Only the plan selection is client-supplied;
/// the caller's identity is taken exclusively from the JWT-authenticated principal.
/// </summary>
public class CreateSubscriptionRequest
{
    /// <summary>Handle of the plan to subscribe to (see GET /api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}