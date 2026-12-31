using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException : Exception
{
    public int StatusCode { get; }
    public HttpStatusCode? UpstreamStatus { get; }

    public MaxioException(int statusCode, string message, HttpStatusCode? upstreamStatus = null)
        : base(message)
    {
        StatusCode = statusCode;
        UpstreamStatus = upstreamStatus;
    }

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an incomplete or unexpected billing response.");
}
