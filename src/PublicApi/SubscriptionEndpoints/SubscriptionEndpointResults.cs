using System;
using System.Collections.Generic;
using System.Linq;
using System.Runtime.ExceptionServices;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.SubscriptionBilling;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointResults
{
    public static IResult MapException(Exception exception)
    {
        switch (exception)
        {
            case SubscriptionPlanNotAvailableException plan:
                return Results.Problem(
                    title: "Plan not available",
                    detail: plan.Message,
                    statusCode: StatusCodes.Status400BadRequest);
            case SubscriberNotFoundException:
                return Results.Problem(
                    title: "Not authenticated",
                    detail: "The authenticated user account was not found.",
                    statusCode: StatusCodes.Status401Unauthorized);
            case SubscriptionOperationInProgressException inProgress:
                return Results.Problem(
                    title: "Subscription operation in progress",
                    detail: inProgress.Message,
                    statusCode: StatusCodes.Status409Conflict);
            case MaxioOutcomeUnknownException unknown:
                return Results.Problem(
                    title: "Billing status unavailable",
                    detail: unknown.Message,
                    statusCode: StatusCodes.Status503ServiceUnavailable);
            case MaxioBillingException billing:
                return MapBillingException(billing);
            default:
                ExceptionDispatchInfo.Capture(exception).Throw();
                return Results.StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    private static IResult MapBillingException(MaxioBillingException exception)
    {
        if (exception.ProviderStatusCode is 401 or 403)
        {
            return Results.Problem(
                title: "Billing provider unavailable",
                detail: "The billing provider rejected the configured credentials.",
                statusCode: StatusCodes.Status502BadGateway);
        }

        if (exception.ProviderStatusCode == 429)
        {
            return Results.Problem(
                title: "Billing provider busy",
                detail: "The billing provider rate limited the request. Retry shortly.",
                statusCode: StatusCodes.Status503ServiceUnavailable);
        }

        if (exception.ProviderStatusCode is >= 400 and < 500)
        {
            var errors = exception.Errors.Count > 0 ? exception.Errors : new List<string> { exception.Message };
            return Results.Problem(
                title: "Billing request rejected",
                detail: string.Join("; ", errors),
                statusCode: exception.ProviderStatusCode.Value);
        }

        return Results.Problem(
            title: "Billing provider unavailable",
            detail: "The billing provider could not complete the request. Retry shortly.",
            statusCode: StatusCodes.Status502BadGateway);
    }
}
