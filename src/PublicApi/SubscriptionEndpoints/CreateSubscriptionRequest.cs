namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to, as listed by GET /api/subscription-plans
    /// (for the seeded eShopOnWeb catalog: "eshop-pro" or "basic-plan").
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;
}