using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public static string? CallerName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value is { Length: > 0 } n && !string.IsNullOrWhiteSpace(n) ? n : null;

    /// <summary>Maps every failure kind to one caller-safe HTTP answer, identically for all endpoints.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return ex.Kind switch
            {
                SubscriptionFailureKind.BadRequest => Results.Problem(ex.Message, statusCode: 400),
                SubscriptionFailureKind.NotFound => Results.Problem(ex.Message, statusCode: 404),
                SubscriptionFailureKind.Rejected => Results.Problem(ex.Message, statusCode: 422),
                SubscriptionFailureKind.UnknownOutcome => Results.Problem(ex.Message, statusCode: 502),
                _ => Results.Problem(ex.Message, statusCode: 503),
            };
        }
    }
}
