using System.Threading;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(Subscriber subscriber, CancellationToken requestAborted)
    {
        Subscriber = subscriber;
        RequestAborted = requestAborted;
    }

    public Subscriber Subscriber { get; }
    public CancellationToken RequestAborted { get; }
}
