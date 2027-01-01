using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public static string? UserName(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? user.FindFirstValue(ClaimTypes.Name) : user.Identity!.Name;

    public static IResult Failure(SubscriptionBillingException ex, BaseMessage message)
    {
        var body = new SubscriptionErrorResponse
        {
            StatusCode = ex.StatusCode,
            Message = ex.Message,
            CorrelationId = message.CorrelationId().ToString(),
        };
        return Results.Json(body, statusCode: ex.StatusCode);
    }

    public static IResult Unauthorized(BaseMessage message) =>
        Failure(new SubscriptionBillingException(401, "Unauthenticated."), message);
}
