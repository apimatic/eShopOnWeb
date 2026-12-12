using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;
using Microsoft.Extensions.Logging;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The single place billing failures become HTTP responses, so every subscription endpoint maps a
/// failure kind the same way.
/// </summary>
internal static class SubscriptionResults
{
    public const string Tag = "SubscriptionEndpoints";

    public static int StatusFor(BillingFailureKind kind) => kind switch
    {
        BillingFailureKind.InvalidRequest => StatusCodes.Status400BadRequest,
        BillingFailureKind.Rejected => StatusCodes.Status422UnprocessableEntity,
        BillingFailureKind.Unavailable => StatusCodes.Status503ServiceUnavailable,
        BillingFailureKind.Timeout => StatusCodes.Status504GatewayTimeout,
        _ => StatusCodes.Status502BadGateway,
    };

    public static IResult Failure(SubscriptionBillingException ex, Guid correlationId, ILogger logger)
    {
        var status = StatusFor(ex.Kind);
        logger.LogWarning("Subscription request {CorrelationId} failed: {Kind} -> HTTP {Status}", correlationId, ex.Kind, status);
        return Results.Json(new SubscriptionErrorResponse
        {
            StatusCode = status,
            Message = ex.Message,
            Details = ex.Details,
            CorrelationId = correlationId,
        }, statusCode: status);
    }

    public static IResult BadRequest(string message, Guid correlationId) =>
        Results.Json(new SubscriptionErrorResponse
        {
            StatusCode = StatusCodes.Status400BadRequest,
            Message = message,
            CorrelationId = correlationId,
        }, statusCode: StatusCodes.Status400BadRequest);

    /// <summary>The caller's identity: the token's name claim.</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.Identity?.IsAuthenticated == true && !string.IsNullOrWhiteSpace(user.Identity.Name)
            ? user.Identity.Name
            : null;
}
