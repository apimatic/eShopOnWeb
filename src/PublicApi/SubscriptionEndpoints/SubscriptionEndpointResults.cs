using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio integration failures onto appropriate HTTP results for the
/// subscription endpoints.
/// </summary>
internal static class SubscriptionEndpointResults
{
    /// <summary>
    /// Returns the HTTP result for a known Maxio-related exception, or null when the
    /// exception is not handled here (in which case the caller should rethrow and let
    /// the global ExceptionMiddleware deal with it).
    /// </summary>
    public static IResult? MapException(Exception exception)
    {
        return exception switch
        {
            UserNotFoundException => Results.Unauthorized(),
            MaxioPlanNotFoundException planNotFound => Results.Problem(
                statusCode: StatusCodes.Status400BadRequest,
                title: "Unknown subscription plan",
                detail: planNotFound.Message),
            MaxioNotConfiguredException notConfigured => Results.Problem(
                statusCode: StatusCodes.Status503ServiceUnavailable,
                title: "Subscription billing is not configured",
                detail: notConfigured.Message),
            MaxioApiException apiError => Results.Problem(
                // Maxio uses 422 for validation problems; surface those to the client as 400s.
                statusCode: apiError.StatusCode == StatusCodes.Status422UnprocessableEntity
                    ? StatusCodes.Status400BadRequest
                    : StatusCodes.Status502BadGateway,
                title: "Maxio API error",
                detail: apiError.Message),
            _ => null
        };
    }
}

/// <summary>
/// Resolves the eShopOnWeb user name from the JWT of an authenticated caller.
/// </summary>
internal static class SubscriptionUser
{
    /// <summary>
    /// Returns the user name claim (the eShopOnWeb identity used to key the Maxio
    /// customer reference), or null when the principal carries no usable identity.
    /// </summary>
    public static string? GetUserName(ClaimsPrincipal? user)
    {
        if (user?.Identity?.Name is { Length: > 0 } identityName)
        {
            return identityName;
        }

        return user?.FindFirst(ClaimTypes.Name)?.Value
            ?? user?.FindFirst("unique_name")?.Value;
    }
}