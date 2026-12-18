using System;
using System.Security.Claims;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal sealed record CallerIdentity(string Reference, string Email);

internal static class SubscriptionEndpointResults
{
    public static bool TryGetCaller(
        HttpContext? httpContext,
        out CallerIdentity? identity,
        out IResult? errorResult)
    {
        identity = null;
        errorResult = null;

        var user = httpContext?.User;
        if (user?.Identity?.IsAuthenticated != true)
        {
            errorResult = Results.Unauthorized();
            return false;
        }

        var username = user.Identity.Name;
        if (string.IsNullOrWhiteSpace(username))
        {
            username = user.FindFirst(ClaimTypes.Name)?.Value
                ?? user.FindFirst(ClaimTypes.Email)?.Value
                ?? user.FindFirst("unique_name")?.Value
                ?? user.FindFirst("email")?.Value;
        }

        if (string.IsNullOrWhiteSpace(username))
        {
            errorResult = Results.Json(
                new ErrorDetails { StatusCode = StatusCodes.Status401Unauthorized, Message = "The token does not contain a user identity." },
                statusCode: StatusCodes.Status401Unauthorized);
            return false;
        }

        var email = user.FindFirst(ClaimTypes.Email)?.Value
            ?? user.FindFirst("email")?.Value
            ?? username;

        identity = new CallerIdentity(
            $"eshop:{username.Trim().ToLowerInvariant()}",
            email.Trim());
        return true;
    }

    public static IResult ToErrorResult(Exception exception, ILogger logger)
    {
        switch (exception)
        {
            case SubscriptionPlanNotFoundException notFound:
                return Results.Json(
                    new ErrorDetails { StatusCode = StatusCodes.Status404NotFound, Message = notFound.Message },
                    statusCode: StatusCodes.Status404NotFound);
            case SubscriptionValidationException validation:
                logger.LogWarning(validation, "Subscription request validation failed.");
                return Results.Json(
                    new ErrorDetails { StatusCode = StatusCodes.Status400BadRequest, Message = validation.Message },
                    statusCode: StatusCodes.Status400BadRequest);
            case MaxioApiException maxio:
                logger.LogError(maxio, "Maxio API request failed with status {MaxioStatus}.", maxio.StatusCode);
                var status = MapMaxioStatus(maxio.StatusCode);
                var message = maxio.Errors.Count > 0 ? string.Join("; ", maxio.Errors) : maxio.Message;
                return Results.Json(
                    new ErrorDetails { StatusCode = status, Message = message },
                    statusCode: status);
            default:
                logger.LogError(exception, "Unexpected error while processing a subscription request.");
                return Results.Json(
                    new ErrorDetails { StatusCode = StatusCodes.Status500InternalServerError, Message = "An unexpected error occurred." },
                    statusCode: StatusCodes.Status500InternalServerError);
        }
    }

    private static int MapMaxioStatus(int maxioStatus)
    {
        return maxioStatus switch
        {
            StatusCodes.Status404NotFound => StatusCodes.Status404NotFound,
            StatusCodes.Status409Conflict => StatusCodes.Status409Conflict,
            StatusCodes.Status422UnprocessableEntity => StatusCodes.Status422UnprocessableEntity,
            StatusCodes.Status429TooManyRequests => StatusCodes.Status503ServiceUnavailable,
            >= 500 => StatusCodes.Status502BadGateway,
            _ => StatusCodes.Status502BadGateway
        };
    }
}
