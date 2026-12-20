namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Stable Maxio product handle from GET /api/subscription-plans.</summary>
    public string PlanHandle { get; set; } = string.Empty;
}
