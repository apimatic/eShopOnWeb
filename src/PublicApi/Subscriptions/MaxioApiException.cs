using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioApiException : Exception
{
    public HttpStatusCode StatusCode { get; }
    public string? ErrorSummary { get; }

    public MaxioApiException(HttpStatusCode statusCode, string? errorSummary = null)
        : base($"The Maxio API returned HTTP {(int)statusCode}.")
    {
        StatusCode = statusCode;
        ErrorSummary = errorSummary;
    }
}
