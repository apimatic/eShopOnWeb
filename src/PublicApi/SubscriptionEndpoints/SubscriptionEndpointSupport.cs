using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller identity comes only from the JWT (ClaimTypes.Name).</summary>
    public static string? GetUserKey(ClaimsPrincipal user)
    {
        var name = user.FindFirst(ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(name) ? null : name.Trim().ToUpperInvariant();
    }

    public static SubscriptionDto ToDto(SubscriptionInfo s) => new()
    {
        SubscriptionId = s.SubscriptionId,
        PlanHandle = s.PlanHandle,
        PlanName = s.PlanName,
        Price = s.Price,
        State = s.State,
        NextBillingDate = s.NextBillingDate
    };

    /// <summary>One mapping from failure kind to HTTP outcome, used by every subscription endpoint.</summary>
    public static IResult ToResult(SubscriptionException ex)
    {
        var status = ex.Failure switch
        {
            SubscriptionFailure.InvalidPlan => StatusCodes.Status400BadRequest,
            SubscriptionFailure.Conflict => StatusCodes.Status409Conflict,
            SubscriptionFailure.ProviderRejected => StatusCodes.Status422UnprocessableEntity,
            _ => StatusCodes.Status503ServiceUnavailable
        };
        return Results.Json(new { statusCode = status, message = ex.Message }, statusCode: status);
    }
}
