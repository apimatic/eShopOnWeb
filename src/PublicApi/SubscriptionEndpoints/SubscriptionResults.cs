using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    /// <summary>The caller's identity: the name claim of the validated JWT.</summary>
    public static string UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? string.Empty;

    /// <summary>Runs a handler and turns a service failure into its HTTP status with a caller-safe message.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> handler)
    {
        try
        {
            return await handler();
        }
        catch (SubscriptionServiceException ex)
        {
            return Results.Json(new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message },
                statusCode: ex.StatusCode);
        }
    }
}
