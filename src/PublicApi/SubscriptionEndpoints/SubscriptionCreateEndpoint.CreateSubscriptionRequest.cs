namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request to subscribe the authenticated user to a plan.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Optional handle of the plan to subscribe to (see GET /api/subscription-plans).
    /// When omitted, the configured default plan is used; if no default is configured and the product family
    /// offers more than one plan, the request is rejected with the list of available handles.
    /// </summary>
    public string? PlanHandle { get; set; }
}