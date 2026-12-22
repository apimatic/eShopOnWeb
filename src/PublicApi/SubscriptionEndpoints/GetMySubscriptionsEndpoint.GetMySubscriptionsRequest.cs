using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class GetMySubscriptionsRequest : BaseRequest
{
    public GetMySubscriptionsRequest(string? userName, CancellationToken cancellationToken = default)
    {
        UserName = userName;
        CancellationToken = cancellationToken;
    }

    public string? UserName { get; }
    public CancellationToken CancellationToken { get; }
}