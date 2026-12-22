namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Subscribes the authenticated user to a plan. At least one of
/// <see cref="PlanId"/> or <see cref="PlanHandle"/> must be supplied.
/// </summary>
public class CreateSubscriptionRequest : BaseRequest
{
    public long? PlanId { get; set; }
    public string? PlanHandle { get; set; }
}