using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class GetSubscriptionPlansRequest : BaseRequest
{
    public GetSubscriptionPlansRequest(CancellationToken cancellationToken = default)
    {
        CancellationToken = cancellationToken;
    }

    public CancellationToken CancellationToken { get; }
}