namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    public SwitchSubscriptionPlanRequest(int subscriptionId, string? planHandle)
    {
        SubscriptionId = subscriptionId;
        PlanHandle = planHandle;
    }

    public int SubscriptionId { get; }
    public string? PlanHandle { get; }
}

/// <summary>Request body naming a plan: <c>{ "planHandle": "basic-plan" }</c>.</summary>
public class PlanSelection
{
    /// <summary>The handle of the target plan, as listed by <c>GET /api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}
