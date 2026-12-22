namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to (e.g. "eshop-pro"). Mutually exclusive with PlanId.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>Numeric id of the plan to subscribe to. Mutually exclusive with PlanHandle.</summary>
    public long? PlanId { get; set; }

    /// <summary>
    /// Set by the endpoint from the authenticated JWT (never trusted from the request body).
    /// </summary>
    public string? Username { get; set; }
}