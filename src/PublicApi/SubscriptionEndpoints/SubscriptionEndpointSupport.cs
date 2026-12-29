using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public record SubscribeRequestBody(string? PlanHandle);

public record SwitchPlanRequestBody(string? PlanHandle);

public record ListPlansResponse(System.Collections.Generic.IReadOnlyList<PlanDto> Plans, bool Truncated);

internal static class SubscriptionEndpointSupport
{
    /// <summary>The caller's identity: the user-name claim of the validated JWT.</summary>
    public static string? UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    public static async Task<IResult> Run(ClaimsPrincipal user, Func<string, Task<IResult>> action)
    {
        var name = UserName(user);
        if (string.IsNullOrWhiteSpace(name)) return Results.Unauthorized();
        return await Run(() => action(name));
    }

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.StatusCode);
        }
    }
}
