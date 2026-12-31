namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>A handle from GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }
}
