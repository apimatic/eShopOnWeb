using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.ApplicationCore.Exceptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

/// <summary>
/// The one place Maxio billing failures become HTTP responses. The service has already
/// converted every SDK failure into a <see cref="MaxioBillingException"/> carrying a
/// caller-safe message and the provider's status (or the mapped transport outcome); this
/// ladder keeps the provider's 4xx the caller can act on, hides our-credential failures
/// (401/403) and rate limits (429) behind 5xx, and defaults to 502 — an unmapped status is
/// an unknown, not a caller error.
/// </summary>
internal static class MaxioErrorResults
{
    public static IResult From(MaxioBillingException ex)
    {
        var (status, message) = Map(ex);
        return Results.Json(
            new ErrorDetails { StatusCode = status, Message = message },
            statusCode: status);
    }

    private static (int Status, string Message) Map(MaxioBillingException ex) => ex.ProviderStatusCode switch
    {
        // Our credentials or our quota — the caller did nothing wrong and cannot fix it.
        401 or 403 => (StatusCodes.Status502BadGateway, "The billing provider is unavailable."),
        429 => (StatusCodes.Status503ServiceUnavailable, "The billing provider is temporarily rate-limiting requests."),

        // The provider rejected the caller's request — hand back the same status.
        >= 400 and < 500 => ((int)ex.ProviderStatusCode!, ex.Message),

        // Transport, provider 5xx, unmapped — no meaningful caller status.
        _ => (StatusCodes.Status502BadGateway, ex.Message),
    };
}