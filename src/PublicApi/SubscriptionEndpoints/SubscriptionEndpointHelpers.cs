using System;
using System.Linq;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.Infrastructure.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Shared plumbing for the subscription endpoints: resolving the caller from the JWT and
/// mapping Maxio API failures onto HTTP problem responses.
/// </summary>
internal static class SubscriptionEndpointHelpers
{
    /// <summary>
    /// Reads the user name (the user's email address in eShopOnWeb) from the authenticated principal.
    /// The JWT issued by the authenticate endpoint carries it as <see cref="ClaimTypes.Name"/>; the
    /// fallbacks cover the short claim names produced by JwtSecurityTokenHandler's claim mapping.
    /// </summary>
    public static string? GetUserName(ClaimsPrincipal principal) =>
        principal.FindFirstValue(ClaimTypes.Name) ??
        principal.FindFirstValue("unique_name") ??
        principal.FindFirstValue("name") ??
        principal.FindFirstValue(ClaimTypes.Email) ??
        principal.Identity?.Name;

    /// <summary>
    /// Resolves the eShopOnWeb identity user behind the access token. Returns the user id (which is
    /// stored as the Maxio customer reference) and user name, or a 401 problem result when the token
    /// cannot be mapped to a known user.
    /// </summary>
    public static async Task<(string? UserId, string? UserName, IResult? Error)> ResolveUserAsync(
        HttpContext httpContext,
        UserManager<ApplicationUser> userManager)
    {
        var userName = GetUserName(httpContext.User);
        if (string.IsNullOrWhiteSpace(userName))
        {
            return (null, null, Problem("The access token does not contain a user name.", StatusCodes.Status401Unauthorized, "Unauthorized", Guid.Empty));
        }

        var user = await userManager.FindByNameAsync(userName);
        if (user is null)
        {
            return (null, null, Problem(
                $"The user '{userName}' from the access token does not exist in this environment.",
                StatusCodes.Status401Unauthorized, "Unauthorized", Guid.Empty));
        }

        return (user.Id, userName, null);
    }

    /// <summary>
    /// Maps a <see cref="MaxioApiException"/> onto an appropriate HTTP response, preserving Maxio's
    /// status semantics (404 unknown plan, 422 validation, 409 duplicate submission, 503 not configured)
    /// and surfacing upstream failures as 502/504.
    /// </summary>
    public static IResult ToProblem(MaxioApiException exception, Guid correlationId)
    {
        var detailParts = exception.Errors.ToList();
        if (detailParts.Count == 0)
        {
            detailParts.Add(exception.Message);
        }

        detailParts.Add($"Correlation id: {correlationId}");

        return exception.StatusCode switch
        {
            StatusCodes.Status404NotFound => Problem(string.Join(" ", detailParts), StatusCodes.Status404NotFound, "Not found", correlationId),
            StatusCodes.Status409Conflict => Problem(string.Join(" ", detailParts), StatusCodes.Status409Conflict, "Conflict", correlationId),
            StatusCodes.Status422UnprocessableEntity => Problem(string.Join(" ", detailParts), StatusCodes.Status422UnprocessableEntity, "Unprocessable entity", correlationId),
            StatusCodes.Status503ServiceUnavailable => Problem(string.Join(" ", detailParts), StatusCodes.Status503ServiceUnavailable, "Service unavailable", correlationId),
            StatusCodes.Status504GatewayTimeout => Problem(string.Join(" ", detailParts), StatusCodes.Status504GatewayTimeout, "Gateway timeout", correlationId),
            _ => Problem(string.Join(" ", detailParts), StatusCodes.Status502BadGateway, "Bad gateway", correlationId)
        };
    }

    /// <summary>
    /// Maps a local validation failure (e.g. a missing plan identifier) onto a problem response.
    /// </summary>
    public static IResult Problem(string detail, int statusCode, string title, Guid correlationId)
    {
        var problem = new ProblemDetails
        {
            Detail = detail,
            Title = title,
            Status = statusCode,
            Extensions = { ["correlationId"] = correlationId }
        };

        return Results.Json(problem, statusCode: statusCode);
    }
}