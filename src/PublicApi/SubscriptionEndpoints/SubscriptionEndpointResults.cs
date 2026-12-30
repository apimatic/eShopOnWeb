using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            var status = ex.Failure switch
            {
                SubscriptionFailure.BadRequest => StatusCodes.Status400BadRequest,
                SubscriptionFailure.Unauthorized => StatusCodes.Status401Unauthorized,
                SubscriptionFailure.NotFound => StatusCodes.Status404NotFound,
                SubscriptionFailure.Rejected => StatusCodes.Status422UnprocessableEntity,
                SubscriptionFailure.Unavailable => StatusCodes.Status503ServiceUnavailable,
                _ => StatusCodes.Status502BadGateway,
            };
            return Results.Json(new { statusCode = status, message = ex.Message }, statusCode: status);
        }
    }
}
