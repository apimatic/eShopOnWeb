namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request to subscribe the authenticated user to a plan.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Optional plan handle (see GET /api/subscription-plans). When omitted, the default
    /// plan of the configured product family is used.
    /// </summary>
    public string? PlanHandle { get; set; }
}