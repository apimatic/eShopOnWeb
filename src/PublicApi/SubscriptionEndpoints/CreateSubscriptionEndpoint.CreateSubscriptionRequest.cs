namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The subscriber is always the caller named by the token, so the body only says what to subscribe to.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}
