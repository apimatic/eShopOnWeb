using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static string? GetUserIdentifier(this ClaimsPrincipal user)
    {
        return user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue("preferred_username")
            ?? user.FindFirstValue("email")
            ?? user.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? user.FindFirstValue("sub")
            ?? user.Identity?.Name;
    }

    public static bool IsKnownSubscriptionException(Exception ex)
    {
        return ex is SubscriptionPlanNotFoundException
            or MaxioConfigurationException
            or MaxioApiException
            or ArgumentException;
    }

    public static IResult FromException(Exception ex)
    {
        if (ex is SubscriptionPlanNotFoundException notFound)
        {
            return Results.BadRequest(new { error = notFound.Message });
        }

        if (ex is ArgumentException argument)
        {
            return Results.BadRequest(new { error = argument.Message });
        }

        if (ex is MaxioConfigurationException configuration)
        {
            return Results.Json(new { error = configuration.Message }, statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (ex is MaxioApiException api)
        {
            if (api.StatusCode == 404)
            {
                return Results.NotFound(new { error = api.Message });
            }

            if (api.StatusCode == 422)
            {
                return Results.Json(new { error = api.Message }, statusCode: StatusCodes.Status422UnprocessableEntity);
            }

            if (api.StatusCode is >= 400 and < 500 &&
                api.StatusCode is not 401 and not 403 and not 429)
            {
                return Results.Json(new { error = api.Message }, statusCode: api.StatusCode);
            }

            var status = api.StatusCode == 429
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status502BadGateway;
            return Results.Json(new { error = api.Message }, statusCode: status);
        }

        return Results.Problem("An unexpected error occurred.");
    }
}
