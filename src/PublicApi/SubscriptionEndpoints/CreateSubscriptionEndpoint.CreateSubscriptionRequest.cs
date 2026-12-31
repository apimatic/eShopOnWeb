namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The handle of one of the plans listed by api/subscription-plans
    /// </summary>
    public string? PlanHandle { get; set; }
}
