using System;
using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed class MaxioException(
    int statusCode,
    string message,
    HttpStatusCode? upstreamStatus = null) : Exception(message)
{
    internal int StatusCode { get; } = statusCode;
    internal HttpStatusCode? UpstreamStatus { get; } = upstreamStatus;

    internal static MaxioException Unavailable(string message)
        => new(StatusCodes.Status503ServiceUnavailable, message);

    internal static MaxioException InvalidResponse(string operation)
        => new(StatusCodes.Status502BadGateway, $"Maxio returned an invalid response for {operation}.");

    internal static MaxioException Rejected(string operation)
        => new(StatusCodes.Status422UnprocessableEntity, $"Maxio rejected the request to {operation}.");
}
