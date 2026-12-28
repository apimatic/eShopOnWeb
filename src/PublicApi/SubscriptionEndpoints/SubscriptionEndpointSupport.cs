using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value
        ?? user.Identity?.Name;

    public static async Task<IResult> Run(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var name = UserName(user);
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        try
        {
            return await action(name);
        }
        catch (SubscriptionException ex)
        {
            return Results.Text(new ErrorDetails { StatusCode = ex.Status, Message = ex.Message }.ToString(),
                "application/json", statusCode: ex.Status);
        }
    }
}
