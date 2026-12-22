namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class MySubscriptionsRequest : BaseRequest
{
    /// <summary>
    /// Identity of the authenticated caller, taken from the JWT. Set by the endpoint, not by clients.
    /// </summary>
    public string? CallerIdentity { get; set; }
}