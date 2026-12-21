namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionCreateRequest : SubscriptionRequestBase
{
    /// <summary>Handle of a plan returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}
