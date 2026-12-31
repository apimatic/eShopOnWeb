using System.Threading;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(Subscriber? subscriber, CancellationToken cancellationToken)
    {
        Subscriber = subscriber;
        CancellationToken = cancellationToken;
    }

    public Subscriber? Subscriber { get; }
    public CancellationToken CancellationToken { get; }
}
