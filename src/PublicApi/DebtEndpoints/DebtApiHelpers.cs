using System.Net;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.DebtEndpoints.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

/// <summary>A simple reason body returned alongside a 4xx/5xx status.</summary>
public record ErrorBody(string Reason);

internal static class DebtApiHelpers
{
    /// <summary>The shopper's identity, taken from the JWT's name claim.</summary>
    internal static string? GetShopper(ClaimsPrincipal user) => user.Identity?.Name;

    /// <summary>
    /// Resolves the Spinwheel user ID the shopper has linked. Returns false (with a 409 result)
    /// when the shopper is not signed in or has not linked a Spinwheel user yet.
    /// </summary>
    internal static bool TryGetLinkedUser(ClaimsPrincipal user, ILinkedUserStore store,
        out string spinwheelUserId, out IResult error)
    {
        spinwheelUserId = string.Empty;
        var shopper = GetShopper(user);
        if (string.IsNullOrEmpty(shopper))
        {
            error = Problem((int)HttpStatusCode.Unauthorized, "You must be signed in.");
            return false;
        }

        var linked = store.GetSpinwheelUserId(shopper);
        if (string.IsNullOrEmpty(linked))
        {
            error = Problem((int)HttpStatusCode.Conflict,
                "No Spinwheel user is linked. Link one with PUT /api/debts/link first.");
            return false;
        }

        spinwheelUserId = linked;
        error = Results.Empty;
        return true;
    }

    /// <summary>Returns a result with the given status code and a reason body.</summary>
    internal static IResult Problem(int statusCode, string reason) =>
        Results.Json(new ErrorBody(reason), statusCode: statusCode);

    /// <summary>
    /// Translates a Spinwheel failure into an HTTP result the mobile app can read. Known upstream
    /// 4xx conditions are surfaced as the matching 4xx with their reason; credential problems and
    /// transport failures become a retryable 502.
    /// </summary>
    internal static IResult FromSpinwheel(SpinwheelException ex)
    {
        if (ex.IsTransport)
            return Problem((int)HttpStatusCode.BadGateway, ex.Message);

        var status = ex.UpstreamStatusCode;
        return status switch
        {
            (int)HttpStatusCode.NotFound => Problem((int)HttpStatusCode.NotFound, ex.Message),
            (int)HttpStatusCode.BadRequest => Problem((int)HttpStatusCode.BadRequest, ex.Message),
            (int)HttpStatusCode.Conflict => Problem((int)HttpStatusCode.Conflict, ex.Message),
            (int)HttpStatusCode.TooManyRequests => Problem((int)HttpStatusCode.TooManyRequests, ex.Message),
            // 401/403 (our credentials) and 5xx are server-side problems — signal a retryable 502.
            _ => Problem((int)HttpStatusCode.BadGateway, "Spinwheel could not complete the request.")
        };
    }
}
