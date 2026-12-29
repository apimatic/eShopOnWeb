using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionResults
{
    /// <summary>One mapping from failure kind to HTTP outcome for every subscription endpoint.</summary>
    public static IResult Problem(SubscriptionException ex) =>
        Results.Json(new { error = ex.Message }, statusCode: ex.HttpStatus);
}
