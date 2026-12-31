using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of a plan returned by <c>GET api/subscription-plans</c>.</summary>
    public string? PlanHandle { get; set; }

    // Set by the endpoint. Being internal, neither is ever bound from the request body.
    internal Subscriber? Subscriber { get; set; }

    internal CancellationToken CancellationToken { get; set; }
}
