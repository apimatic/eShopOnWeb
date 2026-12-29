using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity comes from the JWT (ClaimTypes.Name), never from the request.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value;

    /// <summary>One mapping from failure kind to HTTP outcome for every subscription endpoint.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Text(new ErrorDetails { StatusCode = ex.HttpStatus, Message = ex.Message }.ToString(),
                "application/json", statusCode: ex.HttpStatus);
        }
    }

    public static Task<IResult> RunAs(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var name = UserName(user);
        if (string.IsNullOrWhiteSpace(name)) return Task.FromResult(Results.Unauthorized());
        return Run(() => action(name));
    }
}
