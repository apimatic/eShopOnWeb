using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointErrors
{
    public static IResult FromMaxio(MaxioApiException exception)
    {
        return Results.Problem(
            title: "Maxio could not complete the billing request",
            detail: exception.Message,
            statusCode: StatusCodes.Status502BadGateway);
    }

    public static IResult BillingUnavailable()
    {
        return Results.Problem(
            title: "Subscription billing is unavailable",
            detail: "Check the Maxio configuration and connectivity, then retry.",
            statusCode: StatusCodes.Status503ServiceUnavailable);
    }

    public static IResult InvalidMaxioResponse()
    {
        return Results.Problem(
            title: "Maxio returned an invalid response",
            detail: "Subscription billing could not interpret the Maxio response.",
            statusCode: StatusCodes.Status502BadGateway);
    }
}
