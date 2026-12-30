using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CancelSubscriptionRequest : BaseRequest
{
    public CancelSubscriptionRequest(int subscriptionId, BillingCustomerIdentity caller, CancellationToken cancellationToken)
    {
        SubscriptionId = subscriptionId;
        Caller = caller;
        CancellationToken = cancellationToken;
    }

    public int SubscriptionId { get; }
    internal BillingCustomerIdentity Caller { get; }
    internal CancellationToken CancellationToken { get; }
}
