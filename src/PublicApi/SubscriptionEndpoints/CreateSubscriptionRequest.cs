namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, as returned by
    /// GET /api/subscription-plans. Optional: when omitted, the first available plan in the
    /// configured product family is used.
    /// </summary>
    public string? ProductHandle { get; set; }
}