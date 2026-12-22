namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class GetMySubscriptionsRequest : BaseRequest
{
    /// <summary>The authenticated caller's username (JWT name claim), set by the route handler — never taken from the request.</summary>
    public string Username { get; set; } = string.Empty;
}