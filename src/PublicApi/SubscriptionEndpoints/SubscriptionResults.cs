using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    /// <summary>The caller's identity always comes from the JWT (the token carries the user name only).</summary>
    public static string UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name) ?? "";

    public static async Task<IResult> Handle(HttpContext http, Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            if (ex.RetryAfterSeconds is { } s)
                http.Response.Headers["Retry-After"] = s.ToString();
            return Results.Json(new { statusCode = ex.HttpStatus, message = ex.Message }, statusCode: ex.HttpStatus);
        }
    }
}
