namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    /// <summary>Username of the authenticated caller (populated server-side from the JWT).</summary>
    public string UserName { get; set; } = string.Empty;
}