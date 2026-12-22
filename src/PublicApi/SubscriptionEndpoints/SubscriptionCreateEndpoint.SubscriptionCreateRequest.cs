namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request body for POST /api/subscriptions. Identify the plan by its Maxio product handle
/// (preferred — handles are stable) or by its Maxio product id; optionally pin a specific
/// price point of the plan by handle.
/// </summary>
public class SubscriptionCreateRequest : BaseRequest
{
    /// <summary>Handle of the plan (Maxio product) to subscribe to, e.g. "eshop-pro".</summary>
    public string? ProductHandle { get; set; }

    /// <summary>Id of the plan (Maxio product) to subscribe to. Alternative to <see cref="ProductHandle"/>.</summary>
    public long? ProductId { get; set; }

    /// <summary>Optional handle of a specific price point of the plan.</summary>
    public string? PricePointHandle { get; set; }
}