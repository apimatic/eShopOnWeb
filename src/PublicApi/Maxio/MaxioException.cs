using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an invalid response.");

    public static MaxioException Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable. Please try again.");
}
