namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of one of the plans listed by <c>GET api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }
}
