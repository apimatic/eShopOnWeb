using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.MaxioBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointErrors
{
    public static IResult ToResult(SubscriptionFlowException exception) => exception switch
    {
        InvalidPlanHandleException => Results.BadRequest(new { error = exception.Message }),
        SubscriptionIdentityException => Results.Unauthorized(),
        SubscriptionPendingException => Results.Accepted(value: new { status = "pending", message = exception.Message }),
        MaxioProviderRejectedException => Results.UnprocessableEntity(new { error = exception.Message }),
        MaxioProviderException => Results.Problem(
            title: "Subscription billing is temporarily unavailable.",
            statusCode: StatusCodes.Status502BadGateway),
        _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError)
    };
}
