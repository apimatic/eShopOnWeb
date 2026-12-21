namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to (see GET /api/subscription-plans).
    /// Optional: when omitted, the configured default plan is used, or the only plan
    /// of the configured product family when there is exactly one.
    /// </summary>
    public string? ProductHandle { get; set; }
}