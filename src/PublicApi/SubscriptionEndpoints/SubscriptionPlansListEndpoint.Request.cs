using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlansListRequest : BaseRequest
{
    public CancellationToken Cancellation { get; init; }

    public SubscriptionPlansListRequest(CancellationToken cancellation)
    {
        Cancellation = cancellation;
    }
}
