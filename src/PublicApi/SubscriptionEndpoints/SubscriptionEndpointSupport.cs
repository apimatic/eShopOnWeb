using System;
using System.Collections.Generic;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.Infrastructure.Identity;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>Caller identity comes from the validated JWT only.</summary>
    public static async Task<SubscriberIdentity?> ResolveAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> users)
    {
        var name = principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await users.FindByNameAsync(name);
        if (user is null) return null;
        var email = string.IsNullOrWhiteSpace(user.Email) ? name : user.Email!;
        return new SubscriberIdentity(name, email);
    }

    /// <summary>One mapping from failure kind to HTTP outcome for every subscription endpoint.</summary>
    public static async Task<IResult> RunAsync(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            var body = new Dictionary<string, object?> { ["statusCode"] = ex.StatusCode, ["message"] = ex.Message };
            if (ex.Errors.Count > 0) body["errors"] = ex.Errors;
            return Results.Json(body, statusCode: ex.StatusCode);
        }
    }
}
