using System.Security.Claims;
using System.Text.RegularExpressions;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static partial class SubscriptionEndpointHelpers
{
    public const string IdempotencyKeyHeader = "Idempotency-Key";

    [GeneratedRegex("^[A-Za-z0-9._:-]{1,64}$")]
    private static partial Regex KeyPattern();

    /// <summary>The caller's identity always comes from the validated JWT, never from the body or route.</summary>
    public static string UserName(HttpContext context) =>
        context.User.FindFirstValue(ClaimTypes.Name)
        ?? throw new SubscriptionException(401, "The token carries no user identity.");

    /// <summary>Optional Idempotency-Key header: null when absent, 400 when malformed.</summary>
    public static string? IdempotencyKey(HttpContext context)
    {
        var value = context.Request.Headers[IdempotencyKeyHeader].ToString();
        if (string.IsNullOrWhiteSpace(value))
            return null;
        if (!KeyPattern().IsMatch(value))
            throw new SubscriptionException(400, "Idempotency-Key must be 1-64 characters of [A-Za-z0-9._:-].");
        return value;
    }

    public static string RequirePlan(string? planHandle) =>
        string.IsNullOrWhiteSpace(planHandle)
            ? throw new SubscriptionException(400, "planHandle is required.")
            : planHandle.Trim();
}
