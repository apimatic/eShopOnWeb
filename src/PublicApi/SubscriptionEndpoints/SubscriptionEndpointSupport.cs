using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public static string? UserKey(ClaimsPrincipal user)
    {
        var value = user.FindFirst(ClaimTypes.Name)?.Value;
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }

    public static SubscriptionDto ToDto(Subscriptions.SubscriptionDetails details) => new()
    {
        Id = details.Id,
        Reference = details.Reference,
        PlanHandle = details.PlanHandle,
        PlanName = details.PlanName,
        Price = details.Price,
        State = details.State,
        NextBillingAt = details.NextBillingAt,
        PricePointId = details.PricePointId
    };

    public static IResult Failure(Subscriptions.SubscriptionGatewayException ex)
    {
        var status = ex.Kind switch
        {
            Subscriptions.SubscriptionFailureKind.Conflict => StatusCodes.Status409Conflict,
            Subscriptions.SubscriptionFailureKind.Unavailable => StatusCodes.Status502BadGateway,
            Subscriptions.SubscriptionFailureKind.Unknown => StatusCodes.Status503ServiceUnavailable,
            _ => ex.ProviderStatusCode is >= 400 and < 500
                ? ex.ProviderStatusCode.Value
                : StatusCodes.Status400BadRequest
        };

        // The exception message is caller-safe and never an SDK exception's message.
        return Results.Json(new { statusCode = status, message = ex.Message }, statusCode: status);
    }
}
