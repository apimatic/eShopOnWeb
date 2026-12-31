using System.Security.Claims;
using Microsoft.eShopWeb.ApplicationCore.Billing;

namespace Microsoft.eShopWeb.PublicApi.SubscriptionEndpoints;

internal static class ClaimsPrincipalExtensions
{
    /// <returns>The user the token was issued to, or null if it does not name one.</returns>
    public static Subscriber? ToSubscriber(this ClaimsPrincipal user)
    {
        var userName = user.Identity?.Name;

        // User names are email addresses in eShopOnWeb, so tokens carry no separate email claim today.
        return string.IsNullOrWhiteSpace(userName) ? null : new Subscriber(userName, user.FindFirstValue(ClaimTypes.Email));
    }
}
