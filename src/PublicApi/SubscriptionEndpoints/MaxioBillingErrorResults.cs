using System.Collections.Generic;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// Turns a <see cref="MaxioBillingException"/> into the single caller-facing error shape
/// used by every subscription endpoint. The status was already decided at the service
/// boundary; this only serializes it. Provider details never leak SDK type names or URLs.
/// </summary>
public static class MaxioBillingErrorResults
{
    public record ErrorPayload(int StatusCode, string Message, IReadOnlyList<string>? Errors);

    public static IResult Map(MaxioBillingException ex)
    {
        var status = ex.StatusCode is >= 400 and < 600 ? ex.StatusCode : 500;
        return Results.Json(new ErrorPayload(status, ex.Message, ex.Errors), statusCode: status);
    }
}