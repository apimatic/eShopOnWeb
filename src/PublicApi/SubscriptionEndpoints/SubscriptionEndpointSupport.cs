using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;
using System;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

public class SwitchSubscriptionRequest
{
    public string? PlanHandle { get; set; }
}

public class SubscribeRequest
{
    public string? PlanHandle { get; set; }
}

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>Runs the use-case and maps <see cref="SubscriptionException"/> to a status + message.</summary>
    public static async Task<IResult> Run<T>(Func<Task<T>> action, Func<T, IResult>? success = null)
    {
        try
        {
            var value = await action();
            return success is null ? Results.Ok(value) : success(value);
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new { statusCode = ex.StatusCode, message = ex.Message }, statusCode: ex.StatusCode);
        }
    }

    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;
}
