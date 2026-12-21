using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionsEndpoints;

public class MySubscriptionsRequest : BaseRequest
{
    public MySubscriptionsRequest(string userKey, CancellationToken cancellationToken)
    {
        UserKey = userKey;
        CancellationToken = cancellationToken;
    }

    public string UserKey { get; }
    public CancellationToken CancellationToken { get; }
}
