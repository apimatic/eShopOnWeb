namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Stable handle of the plan to subscribe to (as returned by
    /// GET /api/subscription-plans), e.g. "eshop-pro".
    /// </summary>
    public string ProductHandle { get; set; } = string.Empty;
}