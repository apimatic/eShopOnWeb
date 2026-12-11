using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

public static class SubscriptionExceptionExtensions
{
    public static IResult ToResult(this SubscriptionException ex) =>
        Results.Problem(detail: ex.Message, statusCode: (int)ex.Status);
}
