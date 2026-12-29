using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequestBody(string? PlanHandle);
public record SwitchPlanRequestBody(string? PlanHandle);

internal static class SubscriptionEndpointSupport
{
    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static async Task<IResult> RunAsync(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var name = UserName(user);
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        try
        {
            return await action(name);
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}
