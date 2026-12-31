using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult FromException(SubscriptionBillingException exception)
    {
        var extensions = new Dictionary<string, object?>
        {
            ["outcomeUnknown"] = exception.OutcomeUnknown
        };

        return Results.Problem(
            detail: exception.Message,
            statusCode: exception.StatusCode,
            title: exception.Title,
            extensions: extensions);
    }
}
