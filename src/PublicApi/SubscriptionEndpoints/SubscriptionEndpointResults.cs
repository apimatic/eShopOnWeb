using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult Failure(SubscriptionException ex) =>
        Results.Json(new { statusCode = (int)ex.Status, message = ex.Message }, statusCode: (int)ex.Status);
}
