using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Spinwheel;

namespace Microsoft.eShopWeb.PublicApi.DebtEndpoints;

internal static class DebtEndpointHelpers
{
    /// <summary>
    /// Resolves the caller's Spinwheel user from their JWT identity and the link store.
    /// Returns false and sets <paramref name="error"/> when the caller is unauthenticated
    /// or has not linked a Spinwheel user yet.
    /// </summary>
    public static bool TryResolveLinkedUser(
        HttpContext context,
        ISpinwheelUserLinkStore links,
        out string shopperId,
        out string spinwheelUserId,
        out IResult? error)
    {
        spinwheelUserId = string.Empty;
        error = null;

        shopperId = GetShopperId(context);
        if (string.IsNullOrWhiteSpace(shopperId))
        {
            error = Error(StatusCodes.Status401Unauthorized, "The request is not authenticated.");
            return false;
        }

        if (!links.TryGetSpinwheelUserId(shopperId, out spinwheelUserId))
        {
            error = Error(StatusCodes.Status400BadRequest,
                "No Spinwheel user is linked. Link one with PUT /api/debts/link first.");
            return false;
        }

        return true;
    }

    public static string GetShopperId(HttpContext context) =>
        context.User.FindFirstValue(ClaimTypes.Name)
        ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier)
        ?? context.User.Identity?.Name
        ?? string.Empty;

    public static IResult Error(int statusCode, string reason) =>
        Results.Problem(detail: reason, statusCode: statusCode);

    /// <summary>
    /// Shapes an upstream Spinwheel failure into a response for the mobile app.
    /// A 4xx from Spinwheel is passed through (it is a client-fixable condition);
    /// anything else becomes a 502 so the retrying app treats it as a transient failure.
    /// </summary>
    public static IResult FromUpstream(int upstreamStatusCode, string? reason)
    {
        var status = upstreamStatusCode >= 400 && upstreamStatusCode < 500
            ? upstreamStatusCode
            : StatusCodes.Status502BadGateway;
        return Results.Problem(detail: reason ?? "Spinwheel request failed.", statusCode: status);
    }
}
