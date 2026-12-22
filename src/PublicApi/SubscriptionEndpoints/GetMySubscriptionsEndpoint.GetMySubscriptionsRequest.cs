namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class GetMySubscriptionsRequest : BaseRequest
{
    /// <summary>
    /// Set server-side from the JWT's name claim before the request is handled.
    /// </summary>
    public string Username { get; set; }
}