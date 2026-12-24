namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public sealed class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the Maxio plan to subscribe to (for example "eshop-pro").
    /// Handles are stable across catalog re-seeds; numeric product IDs are not.
    /// </summary>
    public string? PlanHandle { get; set; }
}