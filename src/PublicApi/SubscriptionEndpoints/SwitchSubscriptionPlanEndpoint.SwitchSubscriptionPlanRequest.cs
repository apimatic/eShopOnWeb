namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move the subscription to.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Accepted as an alias of <see cref="PlanHandle"/>.</summary>
    public string? NewPlanHandle { get; set; }

    public string? ResolvedPlanHandle => string.IsNullOrWhiteSpace(PlanHandle) ? NewPlanHandle : PlanHandle;
}
