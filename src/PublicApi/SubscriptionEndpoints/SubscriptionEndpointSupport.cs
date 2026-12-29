using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Maxio;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    /// <summary>Runs a subscription operation for the JWT caller and maps failures to one consistent HTTP shape.</summary>
    public static async Task<IResult> RunAsync(ClaimsPrincipal user, Func<string, Task<object>> action)
    {
        var userName = user.Identity?.Name;
        if (string.IsNullOrWhiteSpace(userName))
        {
            return Results.Unauthorized();
        }

        try
        {
            return Results.Ok(await action(userName));
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }
}

public class ChangePlanRequest
{
    /// <summary>Handle of the plan (product) to move to / subscribe to.</summary>
    public string PlanHandle { get; set; } = "";
}
