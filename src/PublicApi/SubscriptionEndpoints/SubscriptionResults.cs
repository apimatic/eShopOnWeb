using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    /// <summary>Caller identity comes from the JWT only.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    /// <summary>One mapping from translated Maxio failures to HTTP, shared by every subscription endpoint.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try { return await action(); }
        catch (SubscriptionException ex)
        {
            return Results.Text(new ErrorDetails { StatusCode = ex.Status, Message = ex.Message }.ToString(),
                "application/json", System.Text.Encoding.UTF8, ex.Status);
        }
    }
}
