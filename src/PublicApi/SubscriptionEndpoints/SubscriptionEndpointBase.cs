using System;
using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelper
{
    public const string TAG = "SubscriptionEndpoints";

    /// <summary>The caller's identity comes from the JWT (ClaimTypes.Name).</summary>
    public static string? Identity(ClaimsPrincipal user)
    {
        var name = user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name);
        return string.IsNullOrWhiteSpace(name) ? null : name;
    }

    public static IResult Error(SubscriptionException ex, Guid correlationId) =>
        Results.Json(new { statusCode = ex.StatusCode, message = ex.Message, correlationId }, statusCode: ex.StatusCode);
}
