namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Set from the route.</summary>
    public int SubscriptionId { get; set; }

    /// <summary>Handle of the plan to move the subscription to (one returned by GET api/subscription-plans).</summary>
    public string? PlanHandle { get; set; }
}
