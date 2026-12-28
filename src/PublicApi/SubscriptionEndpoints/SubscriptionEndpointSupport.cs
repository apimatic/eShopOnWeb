using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>Caller identity comes from the JWT (ClaimTypes.Name), never from the request body.</summary>
    public static string? CallerName(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    /// <summary>One mapping from failure kind to HTTP outcome, shared by every subscription endpoint.</summary>
    public static IResult ToResult(SubscriptionException ex)
    {
        var status = ex.Failure switch
        {
            SubscriptionFailure.InvalidPlan => StatusCodes.Status400BadRequest,
            SubscriptionFailure.NotFound => StatusCodes.Status404NotFound,
            SubscriptionFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
            SubscriptionFailure.Unavailable => StatusCodes.Status503ServiceUnavailable,
            SubscriptionFailure.Timeout => StatusCodes.Status504GatewayTimeout,
            _ => StatusCodes.Status502BadGateway,
        };
        return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = status, Message = ex.Message }, statusCode: status);
    }
}
