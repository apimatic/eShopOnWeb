using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal sealed class MaxioException : Exception
{
    public int StatusCode { get; }
    public bool CanReconcile { get; }

    public MaxioException(int statusCode, string message, bool canReconcile = false) : base(message)
    {
        StatusCode = statusCode;
        CanReconcile = canReconcile;
    }

    public static MaxioException InvalidResponse() => new(
        StatusCodes.Status502BadGateway, "The billing provider returned an unexpected response.", canReconcile: true);

    public static MaxioException Unavailable() => new(
        StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily unavailable. Please retry.",
        canReconcile: true);
}
