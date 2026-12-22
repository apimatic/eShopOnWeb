using Microsoft.eShopWeb.ApplicationCore.Entities;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(MaxioSubscriber subscriber)
    {
        Subscriber = subscriber;
    }

    /// <summary>Server-resolved caller identity; requests are constructed in the route only.</summary>
    public MaxioSubscriber Subscriber { get; }
}