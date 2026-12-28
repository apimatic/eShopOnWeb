using System.Security.Claims;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Subscriptions;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionResults
{
    public static string? UserName(ClaimsPrincipal user) => user.FindFirst(ClaimTypes.Name)?.Value ?? user.Identity?.Name;

    /// <summary>Maps the service's caller-safe failures to their HTTP status instead of the middleware's blanket 500.</summary>
    public static async Task<IResult> Handle(System.Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (SubscriptionException ex)
        {
            return Results.Json(new BlazorShared.Models.ErrorDetails { StatusCode = ex.StatusCode, Message = ex.Message },
                statusCode: ex.StatusCode);
        }
    }
}
