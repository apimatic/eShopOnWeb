using System;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record PlanHandleRequest(string? PlanHandle);

public record SubscriptionErrorResponse(int StatusCode, string Message, System.Collections.Generic.IReadOnlyList<string> Errors);

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller comes only from the JWT (its name claim); nothing identity-related is read from the request.</summary>
    public static async Task<Caller?> GetCallerAsync(HttpContext http, UserManager<ApplicationUser> users)
    {
        var name = http.User.Identity?.Name;
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await users.FindByNameAsync(name);
        var email = !string.IsNullOrWhiteSpace(user?.Email) ? user!.Email! : name;
        return new Caller(name, email);
    }

    public static async Task<IResult> RunAsync<T>(Func<Task<T>> work, Func<T, IResult>? ok = null)
    {
        try
        {
            var result = await work();
            return ok != null ? ok(result) : Results.Ok(result);
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new SubscriptionErrorResponse(ex.StatusCode, ex.Message, ex.Errors), statusCode: ex.StatusCode);
        }
    }

    public static IResult Unauthorized() => Results.Unauthorized();
}
