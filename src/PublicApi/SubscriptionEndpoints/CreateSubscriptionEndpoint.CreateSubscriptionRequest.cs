namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan from GET /api/subscription-plans. When omitted,
    /// the highest-priced enrollable plan in the configured product family is used.</summary>
    public string? PlanHandle { get; set; }
}
