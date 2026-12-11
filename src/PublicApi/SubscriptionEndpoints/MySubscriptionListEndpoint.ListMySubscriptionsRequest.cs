using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class ListMySubscriptionsRequest : BaseRequest
{
    public ListMySubscriptionsRequest(string userName, CancellationToken requestAborted)
    {
        UserName = userName;
        RequestAborted = requestAborted;
    }

    public string UserName { get; }

    public CancellationToken RequestAborted { get; }
}
