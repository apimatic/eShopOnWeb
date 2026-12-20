namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Stable handle of a plan returned by GET /api/subscription-plans.</summary>
    public string PlanHandle { get; init; } = string.Empty;
}
