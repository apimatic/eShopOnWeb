namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as returned by <c>GET api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    /// <summary>
    /// Optional. Used only when a billing customer has to be created for the caller; an existing
    /// billing customer is never renamed.
    /// </summary>
    public string? FirstName { get; set; }

    /// <summary>Optional. See <see cref="FirstName"/>.</summary>
    public string? LastName { get; set; }
}
