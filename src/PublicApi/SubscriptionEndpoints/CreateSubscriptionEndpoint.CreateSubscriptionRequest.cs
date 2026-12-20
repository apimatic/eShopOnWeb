namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>API handle of a plan returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}
