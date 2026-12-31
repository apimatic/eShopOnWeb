using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public Subscriber Subscriber { get; init; }

    public ListMySubscriptionsRequest(Subscriber subscriber)
    {
        Subscriber = subscriber;
    }
}
