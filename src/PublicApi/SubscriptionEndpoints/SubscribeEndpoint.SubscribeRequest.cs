namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, e.g. the handle of a product
    /// in the configured product family.
    /// </summary>
    public string ProductHandle { get; set; } = string.Empty;
}