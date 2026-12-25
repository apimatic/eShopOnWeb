using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointErrors
{
    public static IResult FromMaxioFailure(MaxioBillingFailureException exception)
    {
        var statusCode = (int?)exception.StatusCode;
        var isWrite = exception.Operation is "CreateCustomer" or "CreateSubscription";

        if (statusCode == (int)HttpStatusCode.TooManyRequests)
        {
            return Results.Problem(statusCode: StatusCodes.Status503ServiceUnavailable, title: "Subscription billing is temporarily unavailable.");
        }

        if (statusCode is (int)HttpStatusCode.Unauthorized or (int)HttpStatusCode.Forbidden)
        {
            return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscription billing is temporarily unavailable.");
        }

        if (isWrite && statusCode is >= 400 and < 500)
        {
            return Results.Problem(statusCode: statusCode, title: "The subscription request could not be completed.");
        }

        return Results.Problem(statusCode: StatusCodes.Status502BadGateway, title: "Subscription billing is temporarily unavailable.");
    }

    public static IResult DeadlineExceeded() =>
        Results.Problem(statusCode: StatusCodes.Status504GatewayTimeout, title: "The billing request exceeded its time limit.");
}
