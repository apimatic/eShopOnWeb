namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan to subscribe to (e.g. "eshop-pro"). Handles are stable
    /// identifiers; Maxio numeric ids are not.
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;
}