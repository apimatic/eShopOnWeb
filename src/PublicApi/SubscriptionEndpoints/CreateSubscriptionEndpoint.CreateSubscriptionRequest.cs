using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    /// <summary>Handle of the plan to subscribe to, as listed by GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    // Set by the endpoint from the access token — never bound from the request body.
    internal BillingCustomerIdentity? Caller { get; set; }
    internal CancellationToken CancellationToken { get; set; }
}
