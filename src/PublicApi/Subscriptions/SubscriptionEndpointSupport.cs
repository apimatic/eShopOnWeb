using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.Subscriptions;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity always comes from the validated JWT, never from the request.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static async Task<IResult> Run<T>(ClaimsPrincipal user, HttpContext http, Func<string, Task<T>> action)
    {
        var name = UserName(user);
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        try
        {
            return Results.Ok(await action(name));
        }
        catch (SubscriptionFailure f)
        {
            if (f.RetryAfterSeconds is int s) http.Response.Headers.RetryAfter = s.ToString();
            return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = f.Status, Message = f.Message },
                statusCode: f.Status);
        }
    }
}
