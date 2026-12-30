using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException : Exception
{
    internal int StatusCode { get; }
    internal HttpStatusCode? UpstreamStatus { get; }

    internal MaxioException(string message, int statusCode = StatusCodes.Status502BadGateway,
        HttpStatusCode? upstreamStatus = null) : base(message)
    {
        StatusCode = statusCode;
        UpstreamStatus = upstreamStatus;
    }
}
