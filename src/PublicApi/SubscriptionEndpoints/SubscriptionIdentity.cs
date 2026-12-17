using System;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionIdentity
{
    public static string? GetUserReference(ClaimsPrincipal user)
    {
        if (user == null)
        {
            return null;
        }

        var value = user.Identity?.Name
            ?? user.FindFirstValue(ClaimTypes.Name)
            ?? user.FindFirstValue(ClaimTypes.Email)
            ?? user.FindFirstValue(JwtRegisteredClaimNames.UniqueName)
            ?? user.FindFirstValue(JwtRegisteredClaimNames.Sub)
            ?? user.FindFirstValue("unique_name")
            ?? user.FindFirstValue("name");

        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }

    public static string GetUserEmail(ClaimsPrincipal user, string fallback)
    {
        var value = user?.FindFirstValue(ClaimTypes.Email)
            ?? user?.FindFirstValue(JwtRegisteredClaimNames.Email)
            ?? fallback;

        if (!string.IsNullOrWhiteSpace(value) && value.Contains('@', StringComparison.Ordinal))
        {
            return value.Trim();
        }

        return $"{fallback}@eshoponweb.local";
    }
}

internal static class SubscriptionEndpointResults
{
    public static IResult FromMaxioException(MaxioApiException exception)
    {
        var payload = new
        {
            error = exception.Message,
            errors = exception.Errors
        };

        return exception.StatusCode switch
        {
            400 => Results.Json(payload, statusCode: StatusCodes.Status400BadRequest),
            404 => Results.Json(payload, statusCode: StatusCodes.Status404NotFound),
            422 => Results.Json(payload, statusCode: StatusCodes.Status422UnprocessableEntity),
            429 => Results.Json(payload, statusCode: StatusCodes.Status503ServiceUnavailable),
            _ => Results.Json(payload, statusCode: StatusCodes.Status502BadGateway)
        };
    }

    public static IResult NotFound(string message)
    {
        return Results.Json(new { error = message }, statusCode: StatusCodes.Status404NotFound);
    }
}
