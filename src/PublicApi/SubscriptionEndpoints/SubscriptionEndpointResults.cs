using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult FromException(Subscriptions.MaxioBillingException exception) =>
        Results.Json(new
        {
            error = exception.Code,
            message = exception.Message
        }, statusCode: exception.StatusCode);
}
