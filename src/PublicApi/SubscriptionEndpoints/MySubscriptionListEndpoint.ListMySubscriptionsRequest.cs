using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(Subscriber? subscriber)
    {
        Subscriber = subscriber;
    }

    public Subscriber? Subscriber { get; }
}
