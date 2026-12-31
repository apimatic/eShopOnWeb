namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to, as listed by api/subscription-plans.
    /// </summary>
    public string? PlanHandle { get; set; }
}
