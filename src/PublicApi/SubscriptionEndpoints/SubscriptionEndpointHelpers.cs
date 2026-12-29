using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointHelpers
{
    /// <summary>The caller's identity comes from the token only; the JWT carries the user name as the Name claim.</summary>
    public static string? UserName(ClaimsPrincipal user) => user.Identity?.Name;

    public static IResult Unauthenticated() => Results.Unauthorized();
}
