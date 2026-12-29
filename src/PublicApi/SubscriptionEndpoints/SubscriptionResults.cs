using System;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionResults
{
    /// <summary>Runs a subscription operation and maps <see cref="SubscriptionException"/> to an HTTP result.</summary>
    public static async Task<IResult> RunAsync<T>(Func<Task<T>> action)
    {
        try
        {
            return Results.Ok(await action());
        }
        catch (SubscriptionException ex)
        {
            var status = ex.Kind switch
            {
                SubscriptionFailure.PlanNotOffered => StatusCodes.Status400BadRequest,
                SubscriptionFailure.NotFound => StatusCodes.Status404NotFound,
                SubscriptionFailure.Conflict => StatusCodes.Status409Conflict,
                SubscriptionFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
                SubscriptionFailure.Unavailable => StatusCodes.Status503ServiceUnavailable,
                SubscriptionFailure.Unauthorized => StatusCodes.Status401Unauthorized,
                _ => StatusCodes.Status502BadGateway,
            };
            return Results.Json(new ErrorDetails { StatusCode = status, Message = ex.Message }, statusCode: status);
        }
    }
}
