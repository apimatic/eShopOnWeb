using System;
using System.Linq;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.Infrastructure.Maxio;
using Microsoft.eShopWeb.Infrastructure.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps Maxio integration failures onto HTTP results, preserving upstream semantics where
/// they are meaningful to the caller (422 validation, 409 duplicate) and masking upstream
/// auth/infrastructure failures as 502 so client credentials are never echoed back.
/// </summary>
internal static class SubscriptionEndpointResults
{
    public static IResult FromException(Exception exception) => exception switch
    {
        SubscriptionUserNotFoundException => Results.Unauthorized(),
        SubscriptionValidationException validation => Results.Json(
            new { errors = validation.Errors },
            statusCode: StatusCodes.Status400BadRequest),
        MaxioApiException maxio => FromMaxioException(maxio),
        _ => throw exception,
    };

    private static IResult FromMaxioException(MaxioApiException exception) => exception.StatusCode switch
    {
        StatusCodes.Status401Unauthorized => MaxioCredentialFailure(),
        StatusCodes.Status403Forbidden => MaxioCredentialFailure(),
        StatusCodes.Status404NotFound => Results.NotFound(new { errors = exception.Errors }),
        StatusCodes.Status409Conflict => Results.Conflict(new { errors = exception.Errors }),
        >= 400 and < 500 => Results.Json(new { errors = exception.Errors }, statusCode: exception.StatusCode),
        _ => Results.Json(
            new { errors = new[] { exception.Message } },
            statusCode: StatusCodes.Status502BadGateway),
    };

    private static IResult MaxioCredentialFailure() => Results.Json(
        new { errors = new[] { "The Maxio API rejected the configured credentials. Check Maxio:ApiKey and Maxio:BaseUrl/Maxio:Subdomain." } },
        statusCode: StatusCodes.Status502BadGateway);
}

/// <summary>
/// Resolves the authenticated eShopOnWeb user name from the JWT caller. Handles both the
/// raw ClaimTypes.Name issued by the authenticate endpoint and the short claim name the
/// JWT handler's inbound claim mapping may produce.
/// </summary>
internal static class SubscriptionCaller
{
    public static string? GetUserName(ClaimsPrincipal principal) =>
        principal.FindFirst(ClaimTypes.Name)?.Value
        ?? principal.FindFirst("unique_name")?.Value
        ?? principal.FindFirst(ClaimTypes.Upn)?.Value
        ?? principal.Identity?.Name;
}