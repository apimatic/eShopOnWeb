using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public sealed class MaxioApiException : Exception
{
    public MaxioApiException(HttpStatusCode statusCode)
        : base("The Maxio Billing API request failed.")
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
