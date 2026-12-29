using System;
using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity always comes from the JWT, never from the request.</summary>
    public static string? Username(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? user.FindFirst(ClaimTypes.Name)?.Value : user.Identity!.Name;

    /// <summary>One mapping from failure kind to HTTP status, shared by every subscription endpoint.</summary>
    public static IResult Failure(MaxioException ex, Guid correlationId)
    {
        var status = ex.Failure switch
        {
            MaxioFailure.BadRequest => HttpStatusCode.BadRequest,
            MaxioFailure.NotFound => HttpStatusCode.NotFound,
            MaxioFailure.Conflict => HttpStatusCode.Conflict,
            MaxioFailure.Refused => HttpStatusCode.UnprocessableEntity,
            MaxioFailure.Timeout => HttpStatusCode.GatewayTimeout,
            MaxioFailure.UnknownOutcome => HttpStatusCode.BadGateway,
            _ => HttpStatusCode.BadGateway,
        };
        var message = ex.Message + (ex.Failure == MaxioFailure.UnknownOutcome ? " Check your subscriptions before retrying." : "");
        return Results.Json(
            new { statusCode = (int)status, message, correlationId },
            statusCode: (int)status);
    }

    public static IResult Unauthorized() => Results.Unauthorized();
}
