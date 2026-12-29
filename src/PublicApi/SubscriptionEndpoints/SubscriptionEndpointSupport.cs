using System;
using System.Security.Claims;
using System.Threading.Tasks;
using BlazorShared.Models;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity always comes from the JWT, never from the request.</summary>
    public static string? Identity(ClaimsPrincipal user) =>
        string.IsNullOrWhiteSpace(user.Identity?.Name) ? null : user.Identity!.Name;

    /// <summary>Turns an already-translated Maxio failure into the HTTP status the caller must see.</summary>
    public static async Task<IResult> Run(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var identity = Identity(user);
        if (identity is null)
            return Results.Unauthorized();
        try
        {
            return await action(identity);
        }
        catch (MaxioBillingException ex)
        {
            return Results.Json(new ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}
