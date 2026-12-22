namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Request listing the authenticated user's subscriptions. Carries no client parameters.
/// </summary>
public class MySubscriptionsRequest : BaseRequest
{
    /// <summary>
    /// Populated by the endpoint from the verified JWT (the caller's identity). The setter is
    /// internal, so a client-supplied value can never be bound from the request.
    /// </summary>
    public string? CallerEmail { get; internal set; }
}