namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>
/// Request to subscribe the authenticated user to a plan.
/// When PlanHandle is omitted, the highest-priced plan that needs no payment method is used.
/// </summary>
public sealed class CreateSubscriptionRequest : BaseRequest
{
    public string? PlanHandle { get; set; }
}
