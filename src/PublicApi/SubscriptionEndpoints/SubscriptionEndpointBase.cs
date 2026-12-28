using System;
using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionHttp
{
    public static string UserName(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name ?? string.Empty;

    public static async Task<IResult> Run(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new ErrorBody(ex.Status, ex.Message, ex.Errors), statusCode: ex.Status);
        }
    }
}
