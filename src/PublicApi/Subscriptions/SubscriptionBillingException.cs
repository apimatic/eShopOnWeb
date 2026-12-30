using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class SubscriptionBillingException : System.Exception
{
    public SubscriptionBillingException(HttpStatusCode statusCode, string safeMessage)
        : base(safeMessage)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
