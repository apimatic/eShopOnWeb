using System.Security.Claims;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio upstream failures onto HTTP results, preserving the upstream
/// validation status (422) and surfacing other failures as 502 Bad Gateway.
/// </summary>
internal static class MaxioErrorResults
{
    public static IResult FromMaxioException(MaxioApiException ex)
    {
        var details = new ErrorDetails
        {
            StatusCode = ex.StatusCode == 422 ? StatusCodes.Status422UnprocessableEntity : StatusCodes.Status502BadGateway,
            Message = ex.Message
        };

        return Results.Json(details, statusCode: details.StatusCode);
    }
}

/// <summary>
/// Resolves the caller's user name from a JWT-authenticated ClaimsPrincipal.
/// The PublicApi issues tokens with ClaimTypes.Name; the fallbacks cover the
/// standard inbound claim-type mappings.
/// </summary>
internal static class UserIdentityResolver
{
    public static string? ResolveUserName(ClaimsPrincipal? user)
    {
        if (user?.Identity?.Name is { Length: > 0 } identityName)
        {
            return identityName;
        }

        return user?.FindFirst(ClaimTypes.Name)?.Value
            ?? user?.FindFirst("unique_name")?.Value
            ?? user?.FindFirst("name")?.Value;
    }
}