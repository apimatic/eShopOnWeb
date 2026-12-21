namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request to subscribe the authenticated user to a plan.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, e.g. "pro-plan".
    /// Optional: when omitted, the configured default
    /// ("Maxio:DefaultProductHandle") is used.
    /// </summary>
    public string? ProductHandle { get; set; }
}