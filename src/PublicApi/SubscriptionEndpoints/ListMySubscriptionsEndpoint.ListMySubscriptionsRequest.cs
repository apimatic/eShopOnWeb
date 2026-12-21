namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>
    /// The caller's eShopOnWeb username, assigned server-side from the JWT — never from
    /// the request (this is a GET with no body).
    /// </summary>
    public string UserName { get; set; } = string.Empty;
}