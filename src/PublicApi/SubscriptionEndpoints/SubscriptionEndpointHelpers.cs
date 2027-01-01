using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    public const string IdempotencyHeader = "Idempotency-Key";

    /// <summary>The caller's identity is the JWT name claim; nothing from the request body is trusted for it.</summary>
    public static string? CallerName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    /// <summary>One mapping from failure kind to HTTP outcome, shared by every subscription endpoint.</summary>
    public static async Task<IResult> RunAsync(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var name = CallerName(user);
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        try
        {
            return await action(name);
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = ex.Status, message = ex.Message }, statusCode: ex.Status);
        }
    }
}
