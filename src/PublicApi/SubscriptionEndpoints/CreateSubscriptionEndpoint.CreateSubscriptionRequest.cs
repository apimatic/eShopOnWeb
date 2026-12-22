namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>
    /// The handle of the plan to subscribe to (e.g. the seeded "eshop-pro" plan). Validated
    /// against the configured Maxio product family's offerable plans before any write; an
    /// omitted handle is rejected with the list of available plans.
    /// </summary>
    public string? PlanHandle { get; init; }
}