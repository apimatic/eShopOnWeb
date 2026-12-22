namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscribeRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to. Optional; when omitted the first
    /// available plan in the configured product family is used.
    /// </summary>
    public string? ProductHandle { get; set; }

    /// <summary>
    /// Identity of the authenticated caller, taken from the JWT. Set by the endpoint, not by clients.
    /// </summary>
    public string? CallerIdentity { get; set; }
}