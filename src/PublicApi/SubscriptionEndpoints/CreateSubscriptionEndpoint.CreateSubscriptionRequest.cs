namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The handle of one of the plans returned by <c>GET api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}
