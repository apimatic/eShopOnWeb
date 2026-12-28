using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelper
{
    public const string TAG = "SubscriptionEndpoints";

    /// <summary>The caller's identity comes from the JWT, never from the request.</summary>
    public static string UserName(ClaimsPrincipal user) => user.Identity?.Name ?? user.FindFirstValue(ClaimTypes.Name) ?? "";

    /// <summary>One mapping from failure kind to HTTP status for every subscription route.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Text(new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message }.ToString(),
                "application/json", System.Text.Encoding.UTF8, ex.StatusCode);
        }
    }
}
