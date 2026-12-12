using System.Collections.Generic;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Maps a <see cref="BillingException"/> to a caller-facing problem response: one mapping shared by every
/// subscription endpoint. Only the caller-safe message travels; SDK exceptions stay in the logs.
/// </summary>
public static class BillingProblem
{
    public static IResult From(BillingException ex, HttpContext httpContext)
    {
        var (status, title) = ex.Kind switch
        {
            BillingErrorKind.InvalidRequest => (StatusCodes.Status400BadRequest, "Invalid subscription request"),
            BillingErrorKind.Conflict => (StatusCodes.Status409Conflict, "Subscription conflict"),
            BillingErrorKind.ProviderRejected => (StatusCodes.Status422UnprocessableEntity, "Rejected by the billing provider"),
            BillingErrorKind.ProviderUnavailable when ex.ProviderStatus == 429 => (StatusCodes.Status503ServiceUnavailable, "Billing temporarily unavailable"),
            BillingErrorKind.ProviderTimeout => (StatusCodes.Status504GatewayTimeout, "Billing provider timeout"),
            _ => (StatusCodes.Status502BadGateway, "Billing provider unavailable"),
        };

        var extensions = new Dictionary<string, object?> { ["traceId"] = httpContext.TraceIdentifier };
        if (ex.ProviderErrors.Count > 0)
            extensions["providerErrors"] = ex.ProviderErrors;

        return Results.Problem(detail: ex.Message, statusCode: status, title: title, extensions: extensions);
    }
}
