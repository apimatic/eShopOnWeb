using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionPlansEndpoints;

public class ListSubscriptionPlansRequest : BaseRequest
{
    public ListSubscriptionPlansRequest(string userKey, CancellationToken cancellationToken)
    {
        UserKey = userKey;
        CancellationToken = cancellationToken;
    }

    public string UserKey { get; }
    public CancellationToken CancellationToken { get; }
}
