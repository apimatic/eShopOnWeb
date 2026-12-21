namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request for GET /api/my-subscriptions. The user name is always populated
/// server-side from the verified JWT.
/// </summary>
public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>The authenticated caller's user name. Never taken from the request.</summary>
    public string? UserName { get; set; }
}