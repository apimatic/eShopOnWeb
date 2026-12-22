using System.Collections.Generic;
using System.Net;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio (Billing API) failures onto appropriate HTTP results.
/// </summary>
internal static class MaxioErrorResults
{
    public static IResult ShopperNotFound() =>
        Json(StatusCodes.Status401Unauthorized,
            "The authenticated shopper could not be resolved to an eShopOnWeb account.");

    public static IResult BadRequest(string message) =>
        Json(StatusCodes.Status400BadRequest, message);

    public static IResult BillingNotConfigured(string message) =>
        Json(StatusCodes.Status503ServiceUnavailable, message);

    public static IResult FromMaxioApiException(MaxioApiException exception) => exception.StatusCode switch
    {
        HttpStatusCode.NotFound =>
            Json(StatusCodes.Status404NotFound, "The requested billing resource was not found."),

        HttpStatusCode.UnprocessableEntity =>
            Json(StatusCodes.Status400BadRequest,
                "The billing system rejected the request.", exception.Errors),

        HttpStatusCode.TooManyRequests =>
            Json(StatusCodes.Status429TooManyRequests,
                "The billing system is rate limiting requests. Please try again shortly."),

        HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden =>
            Json(StatusCodes.Status502BadGateway,
                "The billing system rejected the configured credentials."),

        _ when (int)exception.StatusCode >= 500 =>
            Json(StatusCodes.Status502BadGateway,
                "The billing system is currently unavailable."),

        _ when (int)exception.StatusCode >= 400 =>
            Json(StatusCodes.Status400BadRequest,
                "The billing system rejected the request.", exception.Errors),

        _ =>
            Json(StatusCodes.Status500InternalServerError,
                "An unexpected error occurred while contacting the billing system.")
    };

    private static IResult Json(int statusCode, string message, IReadOnlyList<string>? errors = null) =>
        Results.Json(new ErrorPayload(statusCode, message, errors), statusCode: statusCode);

    private sealed record ErrorPayload(int StatusCode, string Message, IReadOnlyList<string>? Errors);
}