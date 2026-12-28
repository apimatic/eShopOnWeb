using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    public static IResult From(BillingException ex) => ex.Failure switch
    {
        BillingFailure.NotFound => Results.NotFound(new { message = ex.Message }),
        BillingFailure.InvalidRequest => Results.BadRequest(new { message = ex.Message }),
        BillingFailure.Rejected => Results.UnprocessableEntity(new { message = ex.Message }),
        BillingFailure.Overloaded => Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status503ServiceUnavailable),
        BillingFailure.Timeout => Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status504GatewayTimeout),
        _ => Results.Json(new { message = ex.Message }, statusCode: StatusCodes.Status502BadGateway)
    };

    public static string? UserName(System.Security.Claims.ClaimsPrincipal user) =>
        user.FindFirst(System.Security.Claims.ClaimTypes.Name)?.Value ?? user.Identity?.Name;
}
