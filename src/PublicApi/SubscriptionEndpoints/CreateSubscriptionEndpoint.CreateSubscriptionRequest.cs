namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>A plan handle returned by GET /api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}
