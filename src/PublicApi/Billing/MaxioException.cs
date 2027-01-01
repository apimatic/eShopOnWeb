using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException : Exception
{
    public MaxioException(string message, int statusCode = StatusCodes.Status502BadGateway,
        HttpStatusCode? upstreamStatusCode = null, string? retryAfter = null) : base(message)
    {
        StatusCode = statusCode;
        UpstreamStatusCode = upstreamStatusCode;
        RetryAfter = retryAfter;
    }

    public int StatusCode { get; }
    public HttpStatusCode? UpstreamStatusCode { get; }
    public string? RetryAfter { get; }
}
