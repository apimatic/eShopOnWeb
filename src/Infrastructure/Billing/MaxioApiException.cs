using System.Net;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.Infrastructure.Billing;

/// <summary>
/// Maxio answered with an error status.
/// </summary>
public class MaxioApiException : BillingProviderException
{
    public MaxioApiException(HttpStatusCode statusCode, string message)
        : base(message, isTransient: (int)statusCode >= 500
            || statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests)
    {
        StatusCode = statusCode;
    }

    public HttpStatusCode StatusCode { get; }
}
