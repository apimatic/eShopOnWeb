namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request body for subscribing to a plan. The plan is identified by its Maxio product handle
/// (stable across Maxio re-seeds, unlike numeric ids).
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    public string? ProductHandle { get; set; }
}