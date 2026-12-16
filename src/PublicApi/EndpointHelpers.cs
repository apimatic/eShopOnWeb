using System.Security.Claims;
using Microsoft.AspNetCore.Http;
using Microsoft.eShopWeb.PublicApi.Exceptions;

namespace Microsoft.eShopWeb.PublicApi;

public static class EndpointHelpers
{
    public static string GetCallerIdentity(HttpContext context)
    {
        var identity = context.User?.Identity?.Name;
        if (string.IsNullOrWhiteSpace(identity))
        {
            identity = context.User?.FindFirstValue(ClaimTypes.Name);
        }

        if (string.IsNullOrWhiteSpace(identity))
        {
            throw new ApiException(401, "The caller identity is missing from the token.");
        }

        return identity!;
    }

    public static bool IsAdministrator(ClaimsPrincipal? user)
    {
        if (user is null)
        {
            return false;
        }

        return user.IsInRole(BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS) ||
               user.HasClaim(ClaimTypes.Role, BlazorShared.Authorization.Constants.Roles.ADMINISTRATORS);
    }

    public static string? GetHeader(HttpContext context, string headerName)
    {
        if (context.Request.Headers.TryGetValue(headerName, out var value))
        {
            var text = value.ToString();
            return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
        }

        return null;
    }
}
