using System.Threading;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class CreateSubscriptionRequest : BaseRequest
{
    public CreateSubscriptionRequest(string productHandle, string? userName, CancellationToken cancellationToken = default)
    {
        ProductHandle = productHandle;
        UserName = userName;
        CancellationToken = cancellationToken;
    }

    public string ProductHandle { get; }
    public string? UserName { get; }
    public CancellationToken CancellationToken { get; }
}