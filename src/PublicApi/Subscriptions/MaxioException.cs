using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioException : Exception
{
    public MaxioException(int statusCode, string message, HttpStatusCode? upstreamStatus = null) : base(message)
    {
        StatusCode = statusCode;
        UpstreamStatus = upstreamStatus;
    }

    public int StatusCode { get; }
    public HttpStatusCode? UpstreamStatus { get; }

    public static MaxioException MissingConfiguration() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured.");

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an invalid response.");
}
