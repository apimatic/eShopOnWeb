namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The API handle of one of the plans returned by GET /api/subscription-plans.
    /// Numeric Maxio IDs are intentionally not accepted: handles survive re-seeding.
    /// </summary>
    public string? PlanHandle { get; set; }
}
