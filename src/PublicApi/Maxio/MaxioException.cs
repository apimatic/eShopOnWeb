using System;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Maxio;

internal sealed class MaxioException : Exception
{
    private MaxioException(int statusCode, string message) : base(message) => StatusCode = statusCode;

    public int StatusCode { get; }

    public static MaxioException Unconfigured() =>
        new(StatusCodes.Status503ServiceUnavailable, "Subscription billing is unavailable.");

    public static MaxioException Unavailable() =>
        new(StatusCodes.Status503ServiceUnavailable, "Maxio is temporarily unavailable. Please retry.");

    public static MaxioException UnexpectedResponse() =>
        new(StatusCodes.Status502BadGateway, "Maxio returned an unexpected response.");

    public static MaxioException SubscriptionRejected() =>
        new(StatusCodes.Status422UnprocessableEntity, "Maxio could not enroll this account in the selected plan.");

    public static MaxioException EmailRequired() =>
        new(StatusCodes.Status422UnprocessableEntity, "Add an email address to your account before subscribing.");
}
