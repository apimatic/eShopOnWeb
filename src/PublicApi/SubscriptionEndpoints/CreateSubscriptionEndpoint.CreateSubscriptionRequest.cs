namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Stable Maxio API handle of the plan (for example the product handle).
    /// </summary>
    public string? PlanHandle { get; set; }
}
