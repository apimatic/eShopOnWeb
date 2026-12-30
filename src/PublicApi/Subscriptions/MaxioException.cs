using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public static MaxioException Configuration() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is not configured.");

    public static MaxioException Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable.");

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");
}
