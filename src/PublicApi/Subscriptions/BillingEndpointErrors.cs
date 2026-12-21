using System.Net;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

/// <summary>Maps integration failures to RFC 7807 responses without leaking credentials.</summary>
internal static class BillingEndpointErrors
{
    public static IResult ToProblem(Exception exception, ILogger logger, Guid correlationId, string operation)
    {
        logger.LogError(exception, "{Operation} failed (correlation {CorrelationId})", operation, correlationId);

        switch (exception)
        {
            case UnauthorizedAccessException:
                return Results.Problem(
                    title: "Authentication required",
                    detail: "A valid JWT bearer token is required.",
                    statusCode: StatusCodes.Status401Unauthorized,
                    extensions: new Dictionary<string, object?> { ["correlationId"] = correlationId });

            case SubscriptionPlanNotFoundException notFound:
                return Results.Problem(
                    title: "Subscription plan not found",
                    detail: notFound.Message,
                    statusCode: StatusCodes.Status404NotFound,
                    extensions: new Dictionary<string, object?> { ["correlationId"] = correlationId });

            case PaymentMethodRequiredException paymentRequired:
                return Results.Problem(
                    title: "Payment method required",
                    detail: paymentRequired.Message,
                    statusCode: StatusCodes.Status400BadRequest,
                    extensions: new Dictionary<string, object?> { ["correlationId"] = correlationId });

            case MaxioApiException api:
                return Results.Problem(
                    title: "Maxio billing request failed",
                    detail: string.Join("; ", api.Errors),
                    statusCode: IsClientError(api.StatusCode) ? (int)api.StatusCode : StatusCodes.Status502BadGateway,
                    extensions: new Dictionary<string, object?>
                    {
                        ["correlationId"] = correlationId,
                        ["maxioStatus"] = (int)api.StatusCode
                    });

            case MaxioConfigurationException configuration:
                return Results.Problem(
                    title: "Billing configuration error",
                    detail: configuration.Message,
                    statusCode: StatusCodes.Status502BadGateway,
                    extensions: new Dictionary<string, object?> { ["correlationId"] = correlationId });

            default:
                return Results.Problem(
                    title: "Subscription operation failed",
                    statusCode: StatusCodes.Status500InternalServerError,
                    extensions: new Dictionary<string, object?> { ["correlationId"] = correlationId });
        }
    }

    private static bool IsClientError(HttpStatusCode statusCode) =>
        statusCode is HttpStatusCode.BadRequest
            or HttpStatusCode.UnprocessableEntity
            or HttpStatusCode.NotFound
            or HttpStatusCode.Conflict
            or HttpStatusCode.Forbidden;
}
