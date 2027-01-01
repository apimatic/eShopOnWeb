using System;
using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointErrors
{
    public static bool IsHandled(Exception exception) =>
        exception is ShopperNotFoundException ||
        exception is ShopperEmailRequiredException ||
        exception is PlanNotFoundException ||
        exception is SubscriptionEnrollmentInProgressException ||
        exception is MaxioApiException ||
        exception is HttpRequestException ||
        exception is TaskCanceledException ||
        exception is TimeoutException ||
        exception is InvalidOperationException;

    public static IResult ToResult(Exception exception) => exception switch
    {
        ShopperNotFoundException => Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "The authenticated shopper no longer exists."),
        ShopperEmailRequiredException => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, detail: "The shopper account needs an email address before it can subscribe."),
        PlanNotFoundException => Results.Problem(statusCode: StatusCodes.Status404NotFound, detail: "The selected plan is unavailable."),
        SubscriptionEnrollmentInProgressException => Results.Problem(statusCode: StatusCodes.Status409Conflict, detail: "A subscription request for this plan is already in progress."),
        MaxioApiException { StatusCode: HttpStatusCode.UnprocessableEntity } => Results.Problem(statusCode: StatusCodes.Status422UnprocessableEntity, detail: "Maxio rejected the subscription request for this plan."),
        MaxioApiException { StatusCode: HttpStatusCode.TooManyRequests } => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Maxio is temporarily unavailable."),
        MaxioApiException => Results.Problem(statusCode: StatusCodes.Status502BadGateway, detail: "Maxio could not complete the billing request."),
        HttpRequestException or TaskCanceledException or TimeoutException => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "Maxio is temporarily unavailable."),
        InvalidOperationException => Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, detail: "The billing provider is not ready for this request."),
        _ => Results.Problem(statusCode: StatusCodes.Status500InternalServerError)
    };
}
