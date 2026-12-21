using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelper
{
    /// <summary>One mapping from failure kind to HTTP outcome, shared by every subscription endpoint.</summary>
    public static IResult ToResult(MaxioServiceException ex)
    {
        var status = ex.Kind switch
        {
            MaxioFailureKind.PlanNotFound => 404,
            MaxioFailureKind.InvalidRequest => 422,
            MaxioFailureKind.InProgress => 409,
            MaxioFailureKind.UserNotFound => 401,
            MaxioFailureKind.Unknown => 202,
            MaxioFailureKind.Timeout => 504,
            _ => 503
        };
        return Results.Json(new SubscriptionErrorResponse { StatusCode = status, Message = ex.Message }, statusCode: status);
    }
}
