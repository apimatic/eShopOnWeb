using BlazorShared.Models;
using Microsoft.AspNetCore.Mvc;
using Microsoft.eShopWeb.PublicApi.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static ActionResult ToErrorResult(MaxioSubscriptionBillingException exception)
    {
        return new ObjectResult(new ErrorDetails
        {
            StatusCode = exception.StatusCode,
            Message = exception.Message
        })
        {
            StatusCode = exception.StatusCode
        };
    }
}
