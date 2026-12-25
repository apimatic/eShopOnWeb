using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioException : Exception
{
    public MaxioException(int statusCode, string message) : base(message) => StatusCode = statusCode;

    public int StatusCode { get; }

    public static MaxioException Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public static MaxioException InvalidResponse() =>
        new(StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.");
}
