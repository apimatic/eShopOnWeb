using System;
using System.Net;
using System.Net.Http.Headers;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException : Exception
{
    public MaxioException(HttpStatusCode status, string message, HttpStatusCode? upstreamStatus = null,
        RetryConditionHeaderValue? retryAfter = null) : base(message)
    {
        Status = status;
        UpstreamStatus = upstreamStatus;
        RetryAfter = retryAfter;
    }

    public HttpStatusCode Status { get; }
    public HttpStatusCode? UpstreamStatus { get; }
    public RetryConditionHeaderValue? RetryAfter { get; }

    public static MaxioException InvalidResponse() =>
        new(HttpStatusCode.BadGateway, "Maxio returned an unexpected billing response.");
}
