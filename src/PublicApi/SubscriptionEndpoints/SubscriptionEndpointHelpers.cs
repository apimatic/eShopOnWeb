using System;
using System.Security.Claims;
using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static string? GetUserName(HttpContext? httpContext)
    {
        var user = httpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            return null;
        }

        var userName = user.FindFirst(ClaimTypes.Name)?.Value
            ?? user.FindFirst("unique_name")?.Value
            ?? user.FindFirst("name")?.Value
            ?? user.FindFirst("sub")?.Value
            ?? user.Identity.Name;

        return string.IsNullOrWhiteSpace(userName) ? null : userName.Trim();
    }

    public static CancellationToken GetCancellationToken(IHttpContextAccessor httpContextAccessor)
    {
        return httpContextAccessor.HttpContext?.RequestAborted ?? CancellationToken.None;
    }

    public static IResult ValidationError(string message)
    {
        return Results.Json(
            new ApiError
            {
                StatusCode = StatusCodes.Status400BadRequest,
                Message = message
            },
            statusCode: StatusCodes.Status400BadRequest);
    }

    public static IResult Unauthorized(string message)
    {
        return Results.Json(
            new ApiError
            {
                StatusCode = StatusCodes.Status401Unauthorized,
                Message = message
            },
            statusCode: StatusCodes.Status401Unauthorized);
    }

    public static IResult PlanNotFound(SubscriptionPlanNotFoundException exception)
    {
        return Results.Json(
            new ApiError
            {
                StatusCode = StatusCodes.Status404NotFound,
                Message = exception.Message
            },
            statusCode: StatusCodes.Status404NotFound);
    }

    public static IResult ConfigurationError(MaxioConfigurationException exception)
    {
        return Results.Json(
            new ApiError
            {
                StatusCode = StatusCodes.Status503ServiceUnavailable,
                Message = exception.Message
            },
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    public static IResult MaxioError(MaxioApiException exception)
    {
        var statusCode = exception.StatusCode == StatusCodes.Status422UnprocessableEntity
            ? StatusCodes.Status422UnprocessableEntity
            : StatusCodes.Status502BadGateway;

        var message = statusCode == StatusCodes.Status422UnprocessableEntity
            ? "The billing provider rejected the request."
            : "The billing provider request failed.";

        return Results.Json(
            new ApiError
            {
                StatusCode = statusCode,
                Message = message,
                Errors = exception.Errors
            },
            statusCode: statusCode);
    }
}
