using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class HttpContextUserExtensions
{
    public static string? GetUserName(this HttpContext context)
    {
        return context.User.Identity?.Name
               ?? context.User.FindFirst(ClaimTypes.Name)?.Value
               ?? context.User.FindFirst("unique_name")?.Value
               ?? context.User.FindFirst(ClaimTypes.NameIdentifier)?.Value;
    }
}
