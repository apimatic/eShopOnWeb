namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(string username)
    {
        Username = username;
    }

    /// <summary>
    /// The authenticated caller's username. Populated by the endpoint from the JWT.
    /// </summary>
    public string Username { get; init; } = string.Empty;
}