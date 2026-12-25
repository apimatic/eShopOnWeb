using System;
using System.Net;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioBillingException(int statusCode, string message, HttpStatusCode? upstreamStatus = null)
    : Exception(message)
{
    public int StatusCode { get; } = statusCode;
    public HttpStatusCode? UpstreamStatus { get; } = upstreamStatus;

    public static MaxioBillingException InvalidResponse() => new(502, "The billing provider returned an unexpected response.");
    public static MaxioBillingException Unavailable() => new(503, "The billing provider is temporarily unavailable.");
}
