namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>The handle of the plan to subscribe to (e.g. "eshop-pro").</summary>
    public string PlanHandle { get; set; }

    /// <summary>
    /// Set server-side from the JWT's name claim before the request is handled; any value
    /// supplied in the request body is ignored.
    /// </summary>
    public string Username { get; set; }
}