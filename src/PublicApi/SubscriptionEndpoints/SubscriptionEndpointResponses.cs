using System.Net;
using System.Net.Http;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResponses
{
    public static IResult FromException(MaxioApiException exception)
    {
        if (exception.StatusCode == HttpStatusCode.UnprocessableEntity || exception.StatusCode == HttpStatusCode.BadRequest)
        {
            return Results.Json(new SubscriptionErrorResponse { Error = exception.Message }, statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        return Results.Json(
            new SubscriptionErrorResponse { Error = "Maxio could not complete the billing request." },
            statusCode: StatusCodes.Status502BadGateway);
    }

    public static IResult FromException(SubscriptionFlowException exception) =>
        Results.Json(new SubscriptionErrorResponse { Error = exception.Message }, statusCode: (int)exception.StatusCode);

    public static IResult ServiceUnavailable() =>
        Results.Json(
            new SubscriptionErrorResponse { Error = "Maxio could not confirm the billing request. Retry shortly to reconcile its status." },
            statusCode: StatusCodes.Status503ServiceUnavailable);

    public static IResult ServiceUnavailable(HttpRequestException _) => ServiceUnavailable();

    public static IResult ServiceUnavailable(TaskCanceledException _) => ServiceUnavailable();
}
