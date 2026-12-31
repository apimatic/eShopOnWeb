namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan, as listed by <c>GET /api/subscription-plans</c>.</summary>
    public string? ProductHandle { get; set; }
}
