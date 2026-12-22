namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribe the authenticated shopper to a plan. Provide the plan's stable
/// handle (<see cref="PlanHandle"/>) or its numeric id (<see cref="PlanId"/>);
/// the handle is preferred because Maxio reassigns numeric ids on re-seed.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }

    public int? PlanId { get; set; }
}