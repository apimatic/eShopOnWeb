namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>Public request body for POST /api/subscriptions.</summary>
public class SubscribeRequestBody
{
    /// <summary>Handle of the plan (Maxio product) to subscribe to, e.g. "eshop-pro".</summary>
    public string ProductHandle { get; set; } = string.Empty;
}