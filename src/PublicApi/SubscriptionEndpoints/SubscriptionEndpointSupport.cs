using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>The caller's identity comes from the JWT, never from the request.</summary>
    public static string? CallerName(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    /// <summary>One ladder for every endpoint: domain failures keep their status, nothing internal leaks.</summary>
    public static async Task<IResult> RunAsync(ClaimsPrincipal user, Func<string, Task<IResult>> work)
    {
        var name = CallerName(user);
        if (name is null)
            return Results.Unauthorized();
        try
        {
            return await work(name);
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}
