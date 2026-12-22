namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, as listed by
    /// GET /api/subscription-plans.
    /// </summary>
    public string ProductHandle { get; set; } = string.Empty;
}