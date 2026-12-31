namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan, as returned by the subscription plans endpoint.</summary>
    public string PlanHandle { get; set; }
}
