using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult FromException(SubscriptionBillingException exception) =>
        Results.Problem(
            title: exception.StatusCode >= 500 ? "Subscription billing is unavailable." : "Subscription request could not be completed.",
            detail: exception.Message,
            statusCode: exception.StatusCode);
}
