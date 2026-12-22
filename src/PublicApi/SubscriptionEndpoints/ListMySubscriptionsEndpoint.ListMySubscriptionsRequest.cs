namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(string username)
    {
        Username = username;
    }

    /// <summary>
    /// The authenticated user's name, taken from the verified JWT by the endpoint route.
    /// </summary>
    public string Username { get; }
}