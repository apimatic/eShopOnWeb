using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult Problem(SubscriptionBillingException exception, HttpContext? context) =>
        Results.Problem(
            statusCode: exception.StatusCode,
            title: exception.Title,
            extensions: new Dictionary<string, object?>
            {
                ["traceId"] = context?.TraceIdentifier
            });
}
