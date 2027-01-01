using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException : Exception
{
    public MaxioException(int statusCode, string message, HttpStatusCode? upstreamStatus = null,
        int? retryAfterSeconds = null) : base(message)
    {
        StatusCode = statusCode;
        UpstreamStatus = upstreamStatus;
        RetryAfterSeconds = retryAfterSeconds;
    }

    public int StatusCode { get; }
    public HttpStatusCode? UpstreamStatus { get; }
    public int? RetryAfterSeconds { get; }

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing service returned an unexpected response.");
}
