namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>A handle returned by <c>GET api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}
