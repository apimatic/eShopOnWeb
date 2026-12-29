using System;
using System.Security.Claims;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public static class SubscriptionEndpointSupport
{
    public const string TAG = "SubscriptionEndpoints";

    /// <summary>The caller's identity from the validated JWT (the token only carries the user name).</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (SubscriptionException ex)
        {
            return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = ex.Status, Message = ex.Message }, statusCode: ex.Status);
        }
    }
}
