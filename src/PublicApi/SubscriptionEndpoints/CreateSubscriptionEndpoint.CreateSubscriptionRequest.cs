namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The handle of one of the plans returned by GET api/subscription-plans.
    /// </summary>
    public string? PlanHandle { get; set; }
}
