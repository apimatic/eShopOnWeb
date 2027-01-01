using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>The caller's identity always comes from the validated JWT, never from the request body.</summary>
    public static string UserName(ClaimsPrincipal user) => user.Identity?.Name ?? "";

    /// <summary>The one place a billing failure becomes an HTTP answer.</summary>
    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Problem(detail: ex.Message, statusCode: ex.HttpStatus);
        }
    }
}
