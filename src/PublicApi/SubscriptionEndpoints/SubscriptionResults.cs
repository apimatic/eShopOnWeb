using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    /// <summary>The caller's identity is the token's Name claim — never anything from the request.</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    public static IResult From(SubscriptionException ex) => ex.Kind switch
    {
        SubscriptionFailure.BadRequest => Results.Problem(ex.Message, statusCode: StatusCodes.Status400BadRequest),
        SubscriptionFailure.NotFound => Results.Problem(ex.Message, statusCode: StatusCodes.Status404NotFound),
        SubscriptionFailure.Conflict => Results.Problem(ex.Message, statusCode: StatusCodes.Status409Conflict),
        SubscriptionFailure.Unprocessable => Results.Problem(ex.Message, statusCode: StatusCodes.Status422UnprocessableEntity),
        SubscriptionFailure.Timeout => Results.Problem(ex.Message, statusCode: StatusCodes.Status504GatewayTimeout),
        _ => Results.Problem(ex.Message, statusCode: StatusCodes.Status502BadGateway),
    };
}
