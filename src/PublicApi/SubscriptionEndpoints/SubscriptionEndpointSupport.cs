using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity always comes from the JWT.</summary>
    public static string? UserKey(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static IResult Failure(BillingException ex, Guid correlationId)
    {
        var status = ex.Failure switch
        {
            BillingFailure.InvalidRequest => StatusCodes.Status400BadRequest,
            BillingFailure.NotFound => StatusCodes.Status404NotFound,
            BillingFailure.Conflict => StatusCodes.Status409Conflict,
            BillingFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
            BillingFailure.Timeout => StatusCodes.Status504GatewayTimeout,
            _ => StatusCodes.Status502BadGateway,
        };
        return Results.Json(new { statusCode = status, message = ex.Message, correlationId }, statusCode: status);
    }
}
