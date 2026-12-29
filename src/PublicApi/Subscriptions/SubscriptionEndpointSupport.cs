using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>The caller's identity comes from the JWT (the name claim); never from the request body.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    public static async Task<IResult> Execute(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return ex.Failure switch
            {
                SubscriptionFailure.BadRequest => Results.Json(new { message = ex.Message }, statusCode: 400),
                SubscriptionFailure.PlanNotOffered => Results.Json(new { message = ex.Message }, statusCode: 422),
                SubscriptionFailure.Refused => Results.Json(new { message = ex.Message }, statusCode: 422),
                SubscriptionFailure.NotFound => Results.Json(new { message = ex.Message }, statusCode: 404),
                SubscriptionFailure.Timeout => Results.Json(new { message = ex.Message }, statusCode: 504),
                _ => Results.Json(new { message = ex.Message }, statusCode: 502),
            };
        }
    }
}
