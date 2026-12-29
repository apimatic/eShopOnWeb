using System.Security.Claims;
using Microsoft.AspNetCore.Http;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class SubscriptionEndpointSupport
{
    public const string Tag = "SubscriptionEndpoints";

    /// <summary>The caller's identity: the user name claim of the validated JWT (null when absent).</summary>
    public static string? UserName(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.Name);

    public static IResult Unauthenticated() => Results.Unauthorized();
}
