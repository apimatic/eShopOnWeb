namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to (see GET /api/subscription-plans).
    /// Optional; defaults to the demo catalog's default subscribe target when omitted.
    /// </summary>
    public string? PlanHandle { get; set; }
}