using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionPlanRequest : BaseRequest
{
    /// <summary>Handle of the plan to move to, as listed by GET api/subscription-plans.</summary>
    public string? PlanHandle { get; set; }

    // Set by the endpoint from the route and the access token — never bound from the request body.
    internal int SubscriptionId { get; set; }
    internal BillingCustomerIdentity? Caller { get; set; }
    internal CancellationToken CancellationToken { get; set; }
}
