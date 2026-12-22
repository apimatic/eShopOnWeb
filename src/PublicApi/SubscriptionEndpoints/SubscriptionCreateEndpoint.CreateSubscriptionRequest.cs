namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request to subscribe the logged-in shopper to a plan.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// Handle of the plan (Maxio product) to subscribe to, e.g. "eshop-pro".
    /// Must be one of the plans returned by GET /api/subscription-plans.
    /// </summary>
    public string ProductHandle { get; set; } = string.Empty;
}