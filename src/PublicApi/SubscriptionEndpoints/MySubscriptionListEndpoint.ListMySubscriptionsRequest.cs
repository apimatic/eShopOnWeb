using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(BillingCustomerIdentity caller, CancellationToken cancellationToken)
    {
        Caller = caller;
        CancellationToken = cancellationToken;
    }

    internal BillingCustomerIdentity Caller { get; }
    internal CancellationToken CancellationToken { get; }
}
