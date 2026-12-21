namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The Maxio product handle for the chosen plan (as returned by /api/subscription-plans).
    /// Handles are stable; numeric Maxio ids are not.
    /// </summary>
    public string PlanHandle { get; set; } = string.Empty;
}
