using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Identity;
using Microsoft.eShopWeb.ApplicationCore.Subscriptions;
using Microsoft.eShopWeb.Infrastructure.Identity;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SubscriptionPlanRequest
{
    public string? PlanHandle { get; set; }
}

internal static class SubscriptionEndpointSupport
{
    /// <summary>Resolves the caller from the JWT (name claim) against the identity store.</summary>
    public static async Task<SubscriberIdentity?> ResolveUserAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager)
    {
        var name = principal.Identity?.Name ?? principal.FindFirstValue(ClaimTypes.Name);
        if (string.IsNullOrWhiteSpace(name)) return null;
        var user = await userManager.FindByNameAsync(name);
        if (user is null) return null;
        return new SubscriberIdentity(user.Id, user.Email ?? user.UserName ?? name, user.UserName ?? name);
    }

    public static async Task<IResult> RunAsync(ClaimsPrincipal principal, UserManager<ApplicationUser> userManager,
        HttpContext http, Func<SubscriberIdentity, Task<IResult>> action)
    {
        var identity = await ResolveUserAsync(principal, userManager);
        if (identity is null) return Results.Unauthorized();
        try
        {
            return await action(identity);
        }
        catch (SubscriptionException ex)
        {
            var status = ex.Kind switch
            {
                SubscriptionFailureKind.Invalid => StatusCodes.Status400BadRequest,
                SubscriptionFailureKind.NotFound => StatusCodes.Status404NotFound,
                _ => StatusCodes.Status503ServiceUnavailable,
            };
            return Results.Problem(detail: ex.Message, statusCode: status);
        }
        catch (OperationCanceledException) when (!http.RequestAborted.IsCancellationRequested)
        {
            return Results.Problem(detail: "The billing system did not answer in time.", statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }
}
