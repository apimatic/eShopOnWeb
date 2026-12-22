using System;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Billing.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps subscription-billing failures onto HTTP results.
/// </summary>
internal static class SubscriptionEndpointResults
{
    public static IResult FromBillingException(Exception exception)
    {
        return exception switch
        {
            MaxioApiException maxioException => Json(
                MapStatus(maxioException.StatusCode),
                $"Billing system error: {maxioException.Message}"),

            // Raised when Maxio settings (API key / site / product family) are missing.
            InvalidOperationException => Json(
                StatusCodes.Status503ServiceUnavailable,
                $"Subscription billing is not configured: {exception.Message}"),

            ArgumentException => Json(
                StatusCodes.Status400BadRequest,
                exception.Message),

            _ => throw exception,
        };
    }

    private static int MapStatus(int upstreamStatus) => upstreamStatus switch
    {
        StatusCodes.Status400BadRequest => StatusCodes.Status400BadRequest,
        StatusCodes.Status401Unauthorized => StatusCodes.Status401Unauthorized,
        StatusCodes.Status403Forbidden => StatusCodes.Status403Forbidden,
        StatusCodes.Status404NotFound => StatusCodes.Status404NotFound,
        StatusCodes.Status409Conflict => StatusCodes.Status409Conflict,
        422 => 422, // Unprocessable Entity — Maxio validation errors
        StatusCodes.Status429TooManyRequests => StatusCodes.Status429TooManyRequests,
        _ => StatusCodes.Status502BadGateway,
    };

    public static IResult Json(int statusCode, string message) =>
        Results.Text(
            System.Text.Json.JsonSerializer.Serialize(new ErrorDetails { StatusCode = statusCode, Message = message }),
            contentType: "application/json",
            statusCode: statusCode);
}