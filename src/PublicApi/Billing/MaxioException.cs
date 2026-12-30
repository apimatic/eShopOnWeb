using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Billing;

internal sealed class MaxioException(int statusCode, string message) : Exception(message)
{
    public int StatusCode { get; } = statusCode;

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");

    public static MaxioException Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "The billing service is temporarily unavailable.");

    public static MaxioException Rejected() =>
        new(StatusCodes.Status422UnprocessableEntity, "The billing provider could not accept this enrollment.");
}
